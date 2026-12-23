using System.Text;
using Pylon.Core.Domain;
using Pylon.Core.Services;
using Pylon.Core.Terminal;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Pylon.Core.ViewModels.Features.Workspace;

public sealed partial class TerminalTabViewModel : WorkspaceTabViewModel
{
    private static readonly TimeSpan SessionSaveThrottle = TimeSpan.FromSeconds(3);

    private IPowerShellSession _session;
    private readonly IPowerShellSessionFactory _sessionFactory;
    private readonly IReadOnlyDictionary<string, string> _environmentVariables;
    private readonly IUiDispatcher _dispatcher;
    private readonly IBotSessionStore? _botSessionStore;
    private readonly BotModel? _bot;
    private readonly string? _agentBadgeOverride;
    private readonly bool _persistGlobalSession;
    private readonly TerminalTranscriptBuffer _transcript = new();
    private readonly object _streamSync = new();
    private readonly object _persistSync = new();
    private readonly StringBuilder _pendingBeforeAttach = new();

    // Everything the terminal printed (bounded), so a view created again for this tab — switching to another
    // workspace and back rebuilds it — repaints the screen instead of starting blank (an idle agent prints nothing).
    private const int ReplayMaxChars = 256 * 1024;
    private readonly StringBuilder _replay = new();
    private bool _rendererAttachedBefore;
    private bool _reattachChecked;
    private int _lastCols;
    private int _lastRows;

    private string? _restoredTranscript;
    private DateTimeOffset? _restoredActiveAt;
    private bool _isRendererAttached;
    private long _screenSeq;
    private long _snapshotAttachedSeq;
    private DateTimeOffset _lastSavedAt = DateTimeOffset.MinValue;
    private bool _hasUnsavedTranscript;
    private bool _closed;

    public bool IsAgentTerminal => _bot is not null || !string.IsNullOrWhiteSpace(_agentBadgeOverride);
    public bool IsAutoOpened { get; private set; }
    public bool IsClosed => _closed;
    public bool UsesDaemonSession => _session is DaemonPowerShellSession;
    public string? DaemonPipeName => (_session as DaemonPowerShellSession)?.PipeName;
    public string? BotId => _bot?.Id;
    public string? BotName => _bot?.Name;
    public string? AgentBadge => _bot?.AgentBadge ?? _agentBadgeOverride;
    public string? WorktreeId { get; }
    public string? AgentLaunchCommand { get; }
    public string Label { get; private set; }

    /// <summary>The folder the session was opened in (WorkingDirectory follows later `cd`s).</summary>
    public string InitialWorkingDirectory { get; }
    public string? LastAgentSessionId { get; private set; }
    public bool ResumeOnReopen { get; private set; }

    [ObservableProperty]
    private string _workingDirectory;

    [ObservableProperty]
    private bool _isSessionRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PaneDisplayName))]
    private string _shellName = "PowerShell";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AgentType))]
    [NotifyPropertyChangedFor(nameof(HasAgentLogo))]
    [NotifyPropertyChangedFor(nameof(PaneDisplayName))]
    [NotifyPropertyChangedFor(nameof(UsesEscEnterForShiftEnter))]
    [NotifyPropertyChangedFor(nameof(HasAgentStatusBar))]
    private AgentType? _activeAgentType;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAgentStatusBar))]
    [NotifyPropertyChangedFor(nameof(HasSessionMode))]
    [NotifyPropertyChangedFor(nameof(SessionModeLabel))]
    [NotifyPropertyChangedFor(nameof(SessionModeColorKey))]
    [NotifyPropertyChangedFor(nameof(HasSessionModel))]
    [NotifyPropertyChangedFor(nameof(SessionModelText))]
    [NotifyPropertyChangedFor(nameof(HasSessionEffort))]
    [NotifyPropertyChangedFor(nameof(SessionEffortLabel))]
    [NotifyPropertyChangedFor(nameof(SessionEffortColorKey))]
    [NotifyPropertyChangedFor(nameof(HasModelAndEffort))]
    [NotifyPropertyChangedFor(nameof(HasModeAndDetails))]
    private AgentSessionStatus _sessionStatus = AgentSessionStatus.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesEscEnterForShiftEnter))]
    private bool _usesEnhancedKeyboard;

    // Screen model of the live output, so a click can be turned into keys for an agent TUI
    // (menu option -> arrows + Enter, prompt line -> caret moves).
    private readonly VtScreenBuffer _screen = new(120, 30);
    private readonly object _screenSync = new();
    private readonly AgentPresenceTracker _presence = new(AgentPresenceTracker.DefaultPromptResetGracePeriod);
    private readonly AgentSessionStatusTracker _statusTracker = new();

    public bool HasAgentStatusBar => ActiveAgentType.HasValue && SessionStatus.HasAny;
    public bool HasSessionMode => SessionStatus.HasMode;
    public string SessionModeLabel => SessionStatus.ModeLabel ?? string.Empty;
    public string SessionModeColorKey => SessionStatus.ModeColorKey;
    public bool HasSessionModel => !string.IsNullOrWhiteSpace(SessionStatus.DisplayModel);
    public string SessionModelText => SessionStatus.DisplayModel ?? string.Empty;
    public bool HasSessionEffort => !string.IsNullOrWhiteSpace(SessionStatus.EffortLabel);
    public string SessionEffortLabel => SessionStatus.EffortLabel ?? string.Empty;
    public string SessionEffortColorKey => SessionStatus.EffortColorKey;
    public bool HasModelAndEffort => HasSessionModel && HasSessionEffort;
    public bool HasModeAndDetails => HasSessionMode && (HasSessionModel || HasSessionEffort);

    private string? _paneName;

    /// <summary>Optional user-assigned pane alias within the workspace (e.g. "review", "api").</summary>
    public string? PaneName => _paneName;

    public AgentType? AgentType => ActiveAgentType;
    public bool UsesEscEnterForShiftEnter =>
        TerminalKeys.UsesEscEnter(ActiveAgentType) || UsesEnhancedKeyboard;
    public bool HasAgentLogo => ActiveAgentType is Core.Domain.AgentType.Claude
        or Core.Domain.AgentType.Codex
        or Core.Domain.AgentType.Agy
        or Core.Domain.AgentType.Grok;
    public override AgentType? TabAgentType => (FocusedPane ?? this).ActiveAgentType;
    public string PaneDisplayName => ActiveAgentType switch
    {
        Core.Domain.AgentType.Claude => "Claude Code",
        Core.Domain.AgentType.Codex => "Codex",
        Core.Domain.AgentType.Agy => "Antigravity",
        Core.Domain.AgentType.Grok => "Grok",
        _ => string.IsNullOrWhiteSpace(ShellName) ? "PowerShell" : ShellName
    };

    /// <summary>
    /// Unified pane header label shared across GUI, TUI, and <c>pylon agent</c>:
    /// <c>project/pane</c> when split or named (e.g. <c>pylon/1</c>, <c>pylon/review</c>), else <c>project</c>.
    /// </summary>
    public string PaneHeaderText
    {
        get
        {
            var root = RootTab ?? this;
            var baseName = ResolveWorkspaceBaseName(root);
            var panes = root._paneLayout?.Panes().ToList() ?? [this];
            var idx = panes.IndexOf(this);
            return DaemonSessionResolver.FormatPaneAddress(
                baseName,
                _paneName,
                paneIndex: idx >= 0 ? idx + 1 : 1,
                paneCount: Math.Max(1, panes.Count));
        }
    }

    private static string ResolveWorkspaceBaseName(TerminalTabViewModel root)
    {
        var candidate = !string.IsNullOrWhiteSpace(root.Label) ? root.Label.Trim() : root.Title?.Trim() ?? string.Empty;
        if (candidate.EndsWith(" (분할)", StringComparison.Ordinal))
        {
            candidate = candidate[..^" (분할)".Length].Trim();
        }

        if (string.IsNullOrWhiteSpace(candidate) ||
            candidate.Equals("Terminal", StringComparison.OrdinalIgnoreCase) ||
            candidate.Equals("PowerShell", StringComparison.OrdinalIgnoreCase))
        {
            var dir = !string.IsNullOrWhiteSpace(root.InitialWorkingDirectory)
                ? root.InitialWorkingDirectory
                : root.WorkingDirectory;
            var folder = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!string.IsNullOrWhiteSpace(folder))
            {
                return folder;
            }
        }

        return string.IsNullOrWhiteSpace(candidate) ? "terminal" : candidate;
    }

    /// <summary>
    /// Sets or clears this pane's alias (e.g. "review"), syncing both the PTY daemon (for <c>pylon agent</c>)
    /// and the shared workspace layout file (for live TUI ↔ GUI mirroring).
    /// </summary>
    public void SetPaneName(string? name, bool syncDaemonAndLayout = true)
    {
        var normalized = DaemonSessionResolver.NormalizePaneName(name);
        if (string.Equals(_paneName, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _paneName = normalized;
        OnPropertyChanged(nameof(PaneName));
        OnPropertyChanged(nameof(PaneHeaderText));

        if (syncDaemonAndLayout)
        {
            if (_session is DaemonPowerShellSession)
            {
                _ = PylonTerminalDaemonClient.RenameSessionAsync(TabKey, _paneName);
            }

            RootTab.NotifyLayoutChanged();
        }
    }

    public void UpdateLabel(string label)
    {
        var trimmed = label?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return;
        }

        Label = trimmed;
        OnPropertyChanged(nameof(Label));
        RootTab.RefreshAllPaneStates();
        RootTab.SyncRootTabHeader();
    }

    /// <summary>A plain click on the terminal at a live-screen cell (0-based).</summary>
    public void HandleScreenClick(int row, int col)
    {
        string? keys;
        lock (_screenSync)
        {
            keys = TerminalClick.KeysFor(_screen, row, col);
        }

        if (keys is not null)
        {
            _ = SendRawInputAsync(keys);
        }
    }

    partial void OnActiveAgentTypeChanged(AgentType? value)
    {
        RootTab.SyncRootTabHeader();
        RootTab.ActiveAgentChanged?.Invoke(RootTab, EventArgs.Empty);
    }

    partial void OnWorkingDirectoryChanged(string value)
    {
        RootTab.SyncRootTabHeader();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFocusedBorder))]
    private bool _isPaneFocused = true;

    public TerminalTabViewModel RootTab { get; private set; }
    public TerminalTabViewModel? FocusedPane { get; private set; }
    public bool CanCloseSelf => true;

    public event EventHandler<string>? OutputChunkReceived;
    public event EventHandler<(string Snapshot, int Cols, int Rows, bool HasActiveAgent)>? ReattachSnapshotReceived;
    public event EventHandler<(int Cols, int Rows)>? EffectivePtySizeChanged;
    public event EventHandler<string>? WorkingDirectoryChanged;
    public event EventHandler<string>? SessionTitleChanged;
    public event EventHandler? SplitPaneChanged;
    public event EventHandler? FocusTerminalRequested;
    public event EventHandler<string>? NavigationRequested;
    /// <summary>A file path clicked (Ctrl+click) in the terminal output that should open in a Pylon tab.</summary>
    public event EventHandler<string>? OpenFileInPylonRequested;
    public event EventHandler<TerminalTabViewModel>? PromoteChildToRootRequested;
    public event EventHandler? ActiveAgentChanged;

    private string? _lastDetectedSessionTitle;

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
        string? initialSessionId = null,
        bool isSplitChild = false,
        TerminalTabViewModel? parentPane = null,
        TerminalTabViewModel? rootTab = null,
        bool isAutoOpened = false)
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
        _sessionFactory = sessionFactory;
        _environmentVariables = environmentVariables;
        _dispatcher = dispatcher;
        _bot = bot;
        IsAutoOpened = isAutoOpened && !isSplitChild;
        _agentBadgeOverride = string.IsNullOrWhiteSpace(overrideAgentBadge) ? null : overrideAgentBadge.Trim();
        _botSessionStore = botSessionStore;
        _persistGlobalSession = persistGlobalSession;
        _workingDirectory = workingDirectory;
        InitialWorkingDirectory = workingDirectory;
        RootTab = rootTab ?? this;
        _paneLayout = TerminalPaneNode.Leaf(this);
        if (ReferenceEquals(RootTab, this))
        {
            FocusedPane = this;
        }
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

        _activeAgentType = DetectInitialAgentType(bot, _agentBadgeOverride, AgentLaunchCommand);
        if (_activeAgentType.HasValue)
        {
            _presence.OnHookAgent(_activeAgentType.Value);
            _statusTracker.OnLaunchCommand(AgentLaunchCommand);
            _statusTracker.SetActiveAgent(_activeAgentType.Value, workingDirectory);
            _sessionStatus = _statusTracker.Current;
        }

        if (!isSplitChild)
        {
            SyncRootTabHeader();
        }

        _session = sessionFactory.Create(new PowerShellSessionOptions(
            workingDirectory,
            environmentVariables,
            StartupCommand: AgentLaunchCommand,
            // The view has not measured itself yet; 0 lets a reattached daemon session keep its size.
            InitialCols: 0,
            InitialRows: 0,
            SessionKey: tabKey));

        WireSessionEvents(_session);

        StartSession();
    }

    private void WireSessionEvents(IPowerShellSession session)
    {
        session.OutputReceived += OnSessionOutput;
        session.Exited += OnSessionExited;
        if (session is DaemonPowerShellSession daemonSession)
        {
            daemonSession.EffectiveSizeChanged += OnDaemonEffectiveSizeChanged;
        }
    }

    private void UnwireSessionEvents(IPowerShellSession session)
    {
        session.OutputReceived -= OnSessionOutput;
        session.Exited -= OnSessionExited;
        if (session is DaemonPowerShellSession daemonSession)
        {
            daemonSession.EffectiveSizeChanged -= OnDaemonEffectiveSizeChanged;
        }
    }

    private void OnDaemonEffectiveSizeChanged(object? sender, (int Cols, int Rows) size)
    {
        if (_closed || size.Cols <= 0 || size.Rows <= 0)
        {
            return;
        }

        lock (_screenSync)
        {
            _screen.Resize(size.Cols, size.Rows);
        }

        EffectivePtySizeChanged?.Invoke(this, size);
    }

    public bool WasReattachedToDaemon => _session.WasReattached;
    public int DaemonSnapshotCols => _session is DaemonPowerShellSession ds ? ds.SnapshotCols : 0;
    public int DaemonSnapshotRows => _session is DaemonPowerShellSession ds ? ds.SnapshotRows : 0;
    public bool HasActiveOrDaemonAgent =>
        ActiveAgentType.HasValue ||
        (_session is DaemonPowerShellSession { InitialActiveAgent: { Length: > 0 } });

    public bool IsInAlternateScreen
    {
        get
        {
            lock (_screenSync)
            {
                return _screen.IsAlternateScreen;
            }
        }
    }

    public bool HasPendingTypedInput => _presence.HasPendingTypedInput;
    public bool HasActiveChildProcess => _session.HasActiveChildProcess;

    public void MarkExplicitlyOpened() => IsAutoOpened = false;

    /// <summary>
    /// True when this terminal was auto-opened on workspace switch and is currently idle
    /// (single pane, no active agent, no alternate-screen TUI, no unsubmitted prompt text,
    /// and no local child process). Daemon-backed tabs must additionally confirm child-process
    /// and multi-client state with the daemon before closing.
    /// </summary>
    public bool CanAutoCloseOnScopeLeave()
    {
        if (_closed || !IsAutoOpened || IsSplitChild || HasSplitPane || IsInMultiPaneTab)
        {
            return false;
        }

        if (IsAgentTerminal || !string.IsNullOrWhiteSpace(AgentLaunchCommand))
        {
            return false;
        }

        if (HasActiveOrDaemonAgent || HasActiveAgentInAnyPane())
        {
            return false;
        }

        if (IsInAlternateScreen || HasPendingTypedInput || HasActiveChildProcess)
        {
            return false;
        }

        return true;
    }

    public string AttachRendererAndTakeInitialOutput() =>
        AttachRendererAndTakeInitialOutputWithState().Output;

    public (string Output, bool IsReattach) AttachRendererAndTakeInitialOutputWithState()
    {
        var (output, isReattach, _, _) = AttachRendererAndTakeSnapshot();
        return (output, isReattach);
    }

    public (string Output, bool IsReattach, int SnapshotCols, int SnapshotRows) AttachRendererAndTakeSnapshot()
    {
        lock (_streamSync)
        {
            _isRendererAttached = true;
            if (_rendererAttachedBefore)
            {
                _pendingBeforeAttach.Clear();
                // Serialize the live VT screen model instead of replaying raw historical chunks:
                // the raw log mixes past terminal widths and loses earlier mode toggles when capped,
                // whereas _screen.Serialize() reproduces the exact grid, colors, alt-screen, and modes
                // without terminal query sequences.
                string snapshot;
                int snapCols;
                int snapRows;
                lock (_screenSync)
                {
                    snapshot = _screen.Serialize();
                    snapCols = _screen.Cols;
                    snapRows = _screen.Rows;
                    _snapshotAttachedSeq = _screenSeq;
                }

                return (snapshot, IsReattach: true, snapCols, snapRows);
            }

            _rendererAttachedBefore = true;
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(_restoredTranscript))
            {
                sb.Append(_restoredTranscript);
                var ts = (_restoredActiveAt ?? DateTimeOffset.Now).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                sb.Append($"\r\n\x1B[90m─── 이전 세션 기록 복원 ({ts}) ───\x1B[0m\r\n");
                _restoredTranscript = null;
            }

            var hasPending = _pendingBeforeAttach.Length > 0;
            if (hasPending)
            {
                sb.Append(_pendingBeforeAttach);
                _pendingBeforeAttach.Clear();
            }

            // The replay already holds the pending chunks; put the restored part in front of them.
            var initial = sb.ToString();
            _replay.Clear().Append(initial);
            var isDaemonReattach = _session.WasReattached;
            var snapshotCols = hasPending ? DaemonSnapshotCols : 0;
            var snapshotRows = hasPending ? DaemonSnapshotRows : 0;
            return (initial, IsReattach: isDaemonReattach, snapshotCols, snapshotRows);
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

        if (!IsPaneFocused)
        {
            _dispatcher.Invoke(NotifyPaneFocused);
        }

        _presence.OnInput(data);
        _statusTracker.OnInput(data);
        SyncActiveAgentFromPresence();
        SyncSessionStatusFromTracker();
        return _session.SendInputAsync(data);
    }

    public Task SendCommandAsync(string command)
    {
        if (_closed || string.IsNullOrWhiteSpace(command))
        {
            return Task.CompletedTask;
        }

        _presence.OnLaunchCommand(command);
        _statusTracker.OnLaunchCommand(command);
        SyncActiveAgentFromPresence();
        SyncSessionStatusFromTracker();
        return _session.SendCommandAsync(command);
    }

    public void UpdateDetectedAgent(AgentType? agentType)
    {
        if (agentType.HasValue)
        {
            _presence.OnHookAgent(agentType.Value);
        }
        else
        {
            _presence.Reset();
        }

        SyncActiveAgentFromPresence();
    }

    public void ApplyHookSessionTelemetry(string? permissionMode, string? model, string? effort)
    {
        if (_closed)
        {
            return;
        }

        if (_statusTracker.OnHookTelemetry(permissionMode, model, effort))
        {
            SyncSessionStatusFromTracker();
        }
    }

    private void SyncActiveAgentFromPresence()
    {
        var tracked = _presence.ActiveAgent;
        var statusChanged = _statusTracker.SetActiveAgent(tracked, WorkingDirectory);
        if (ActiveAgentType == tracked && !statusChanged)
        {
            return;
        }

        var nextStatus = _statusTracker.Current;
        _dispatcher.Invoke(() =>
        {
            if (!_closed)
            {
                if (ActiveAgentType != tracked)
                {
                    ActiveAgentType = tracked;
                }

                if (!Equals(SessionStatus, nextStatus))
                {
                    SessionStatus = nextStatus;
                }
            }
        });
    }

    private void SyncSessionStatusFromTracker()
    {
        var nextStatus = _statusTracker.Current;
        if (Equals(SessionStatus, nextStatus))
        {
            return;
        }

        _dispatcher.Invoke(() =>
        {
            if (!_closed && !Equals(SessionStatus, nextStatus))
            {
                SessionStatus = nextStatus;
            }
        });
    }

    private static AgentType? DetectInitialAgentType(BotModel? bot, string? badgeOverride, string? launchCommand)
    {
        if (bot is not null && bot.AgentType is Core.Domain.AgentType.Claude or Core.Domain.AgentType.Codex or Core.Domain.AgentType.Agy)
        {
            return bot.AgentType;
        }

        if (!string.IsNullOrWhiteSpace(badgeOverride) && AgentTypeMetadata.TryParseAgentType(badgeOverride, out var fromBadge)
            && fromBadge is Core.Domain.AgentType.Claude or Core.Domain.AgentType.Codex or Core.Domain.AgentType.Agy)
        {
            return fromBadge;
        }

        return AgentPresenceTracker.ParseAgentFromCommandLine(launchCommand);
    }

    public void ResizeTerminal(int cols, int rows)
    {
        if (_closed)
        {
            return;
        }

        _lastCols = cols;
        _lastRows = rows;
        _session.Resize(cols, rows);
        lock (_screenSync)
        {
            _screen.Resize(cols, rows);
        }
    }

    public void RestartSession()
    {
        if (_closed)
        {
            return;
        }

        try
        {
            UnwireSessionEvents(_session);
            // Detach, not Dispose: a daemon "kill" for this key could land after the new session below took
            // the key over. The new session replaces the old shell itself (ReplaceExisting).
            _session.Detach();
        }
        catch
        {
            // Ignore errors while tearing down old session
        }

        const string banner = "\r\n\x1B[90m─── Pylon 설정 적용을 위해 터미널을 재시작합니다 ───\x1B[0m\r\n";
        OnSessionOutput(this, banner);

        _session = _sessionFactory.Create(new PowerShellSessionOptions(
            WorkingDirectory,
            _environmentVariables,
            StartupCommand: AgentLaunchCommand,
            InitialCols: _lastCols,
            InitialRows: _lastRows,
            // The same key as before, so the terminal is still this tab after the app restarts.
            SessionKey: TabKey,
            ReplaceExisting: true));
        WireSessionEvents(_session);
        StartSession();

        if (!IsSplitChild)
        {
            foreach (var pane in OtherPanes())
            {
                pane.RestartSession();
            }
        }
    }

    public void UpdateAgentSession(string? sessionId, bool resumeOnReopen = true)
    {
        LastAgentSessionId = sessionId;
        ResumeOnReopen = resumeOnReopen;
        PersistBotSession(force: true);
    }

    public void PersistBotSession(bool force = false)
    {
        if (!_persistGlobalSession || _bot is null || _botSessionStore is null)
        {
            return;
        }

        lock (_persistSync)
        {
            if (_closed && !force)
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
    }

    public void NotifyPaneFocused()
    {
        RootTab.SetFocusedPane(this);
    }

    private bool _pendingFocusRequest;

    public void RequestTerminalFocus()
    {
        if (FocusTerminalRequested is { } handler)
        {
            _pendingFocusRequest = false;
            handler.Invoke(this, EventArgs.Empty);
        }
        else
        {
            _pendingFocusRequest = true;
        }
    }

    public bool ConsumePendingFocusRequest()
    {
        if (!_pendingFocusRequest)
        {
            return false;
        }

        _pendingFocusRequest = false;
        return true;
    }

    public void RequestTabNavigation(string action)
    {
        RootTab.NavigationRequested?.Invoke(RootTab, action);
    }

    public void RequestOpenFileInPylon(string fullPath)
    {
        RootTab.OpenFileInPylonRequested?.Invoke(RootTab, fullPath);
    }

    public void FocusRelativePane(int delta)
    {
        var panes = RootTab.EnumeratePanes().ToList();
        if (panes.Count > 1)
        {
            var currentIndex = panes.IndexOf(this);
            if (currentIndex < 0)
            {
                currentIndex = panes.IndexOf(RootTab.FocusedPane ?? this);
            }

            var nextIndex = currentIndex + delta;
            if (nextIndex >= 0 && nextIndex < panes.Count)
            {
                var target = panes[nextIndex];
                RootTab.SetFocusedPane(target);
                target.RequestTerminalFocus();
                return;
            }
        }

        RequestTabNavigation(delta < 0 ? "prevTab" : "nextTab");
    }

    public void SetFocusedPane(TerminalTabViewModel target)
    {
        if (!ReferenceEquals(RootTab, this))
        {
            RootTab.SetFocusedPane(target);
            return;
        }

        FocusedPane = target;
        foreach (var pane in EnumeratePanes())
        {
            pane.IsPaneFocused = ReferenceEquals(pane, target);
            pane.OnPropertyChanged(nameof(ShowFocusedBorder));
        }

        SyncRootTabHeader();
    }

    public void SyncRootTabHeader()
    {
        if (!ReferenceEquals(RootTab, this))
        {
            RootTab.SyncRootTabHeader();
            return;
        }

        if (_bot is null)
        {
            Title = TerminalSessionKey.IsAutomation(TabKey) && !string.IsNullOrWhiteSpace(Label)
                ? Label
                : string.IsNullOrWhiteSpace(WorktreeId)
                    ? "Terminal"
                    : $"Terminal · {ResolveTabBaseName(FocusedPane ?? this)}";
        }

        OnPropertyChanged(nameof(TabAgentType));
        OnPropertyChanged(nameof(HasTabAgentLogo));
    }

    private string ResolveTabBaseName(TerminalTabViewModel focused)
    {
        var fallback = string.IsNullOrWhiteSpace(Label) ? "PowerShell" : Label.Trim();
        if (string.Equals(focused.WorkingDirectory, WorkingDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return fallback;
        }

        var trimmed = focused.WorkingDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var folderName = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(folderName) ? fallback : folderName;
    }

    public bool HasActiveAgentInAnyPane()
    {
        return RootTab.EnumeratePanes().Any(p => p.IsSessionRunning && p.ActiveAgentType.HasValue);
    }

    public AgentType? GetFirstActiveAgentInAnyPane()
    {
        foreach (var pane in RootTab.EnumeratePanes())
        {
            if (pane.ActiveAgentType.HasValue)
            {
                return pane.ActiveAgentType.Value;
            }
        }

        return null;
    }

    private string ResolveCurrentWorkingDirectory()
    {
        string? promptCwd;
        lock (_screenSync)
        {
            promptCwd = _screen.ShellPromptFolder();
        }

        if (!string.IsNullOrWhiteSpace(promptCwd) && Directory.Exists(promptCwd))
        {
            return promptCwd;
        }

        return WorkingDirectory;
    }

    public override void OnClosed()
    {
        CloseInternal(detachOnly: false);
    }

    public void DetachForShutdown()
    {
        CloseInternal(detachOnly: true);
    }

    private void CloseInternal(bool detachOnly)
    {
        if (_closed)
        {
            return;
        }

        _closed = true;

        // The tab closing takes its other panes with it.
        if (!IsSplitChild)
        {
            foreach (var pane in OtherPanes())
            {
                if (detachOnly)
                {
                    pane.DetachForShutdown();
                }
                else
                {
                    pane.OnClosed();
                }
            }
        }

        PersistBotSession(force: true);

        UnwireSessionEvents(_session);

        if (detachOnly)
        {
            _session.Detach();
        }
        else
        {
            EndSessionOnClose();
        }
    }

    /// <summary>
    /// A-plan shutdown: keep panes with a live agent detached in the daemon so background work survives
    /// UI restarts, while synchronously killing plain shell panes that have no active agent (unless
    /// another client such as the TUI is also attached to the same session).
    /// </summary>
    public void CloseForShutdown(bool preserveActiveAgentsOnly)
    {
        if (!preserveActiveAgentsOnly)
        {
            DetachForShutdown();
            return;
        }

        if (_closed)
        {
            return;
        }

        _closed = true;

        if (!IsSplitChild)
        {
            foreach (var pane in OtherPanes())
            {
                pane.CloseForShutdown(preserveActiveAgentsOnly: true);
            }
        }

        PersistBotSession(force: true);

        UnwireSessionEvents(_session);

        if (HasActiveOrDaemonAgent)
        {
            _session.Detach();
            return;
        }

        EndPlainSessionOnShutdownSync();
    }

    private void EndPlainSessionOnShutdownSync()
    {
        if (_session is not DaemonPowerShellSession daemonSession)
        {
            _session.Dispose();
            return;
        }

        try
        {
            var sessions = PylonTerminalDaemonClient.ListSessionsAsync(daemonSession.PipeName, timeoutMs: 400)
                .GetAwaiter()
                .GetResult();
            var info = sessions.FirstOrDefault(s =>
                string.Equals(s.SessionKey, daemonSession.SessionKey, StringComparison.OrdinalIgnoreCase));
            // Keep alive if another window mirrors it or the daemon itself detected an active agent.
            if (info is { ClientCount: > 1 } || !string.IsNullOrWhiteSpace(info?.ActiveAgent))
            {
                daemonSession.Detach();
                return;
            }
        }
        catch
        {
            // Fall through to kill on transient query failure.
        }

        daemonSession.Dispose();
    }

    /// <summary>
    /// The user closed this terminal: end its session, unless another window (the TUI, another tab)
    /// still shows the same daemon session. Then only this view lets go and the other keeps working.
    /// When <paramref name="forceKill"/> is true (a split pane removed from the shared layout), the
    /// other window is about to drop that pane too, so we kill it directly instead of double-detaching.
    /// </summary>
    private void EndSessionOnClose(bool forceKill = false)
    {
        if (_session is not DaemonPowerShellSession daemonSession)
        {
            _session.Dispose();
            return;
        }

        _ = Task.Run(async () =>
        {
            if (forceKill)
            {
                daemonSession.Dispose(); // tells the daemon to kill the session
                return;
            }

            var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(daemonSession.PipeName, timeoutMs: 600);
            var info = sessions.FirstOrDefault(s => string.Equals(s.SessionKey, daemonSession.SessionKey, StringComparison.OrdinalIgnoreCase));
            if (info is { ClientCount: > 1 })
            {
                daemonSession.Detach();
            }
            else
            {
                daemonSession.Dispose(); // tells the daemon to kill the session
            }
        });
    }

    private void StartSession()
    {
        _ = Task.Run(() =>
        {
            if (_closed)
            {
                return;
            }

            try
            {
                _session.Start();
                if (_closed)
                {
                    return;
                }

                var isRunning = _session.IsRunning;
                var shellName = _session.ShellDisplayName;
                AgentType? daemonActiveAgent = null;
                if (_session is DaemonPowerShellSession { InitialActiveAgent: { } agentName } &&
                    AgentTypeMetadata.TryParseAgentType(agentName, out var parsedAgent))
                {
                    daemonActiveAgent = parsedAgent;
                }

                _dispatcher.Invoke(() =>
                {
                    if (!_closed)
                    {
                        IsSessionRunning = isRunning;
                        ShellName = shellName;
                        if (daemonActiveAgent.HasValue && !_presence.ActiveAgent.HasValue)
                        {
                            _presence.OnHookAgent(daemonActiveAgent.Value);
                            _statusTracker.SetActiveAgent(daemonActiveAgent.Value, WorkingDirectory);
                            ActiveAgentType = daemonActiveAgent.Value;
                            SessionStatus = _statusTracker.Current;
                        }
                    }
                });

                if (!_closed)
                {
                    PersistBotSession(force: false);
                }
            }
            catch (Exception ex)
            {
                if (_closed)
                {
                    return;
                }

                _dispatcher.Invoke(() =>
                {
                    if (!_closed)
                    {
                        IsSessionRunning = false;
                    }
                });

                EmitOutput($"\x1B[31mPowerShell ConPTY 시작 실패: {ex.Message}\x1B[0m\r\n");
            }
        });
    }

    private void OnSessionOutput(object? sender, string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return;
        }

        var isInitialDaemonReattach = DropRestoredTranscriptIfReattached();
        var detectedCwd = _transcript.Append(chunk);
        string? promptCwd;
        bool enhancedKeyboard;
        long chunkSeq;
        lock (_screenSync)
        {
            _screen.Feed(chunk);
            chunkSeq = ++_screenSeq;
            promptCwd = detectedCwd is null ? _screen.ShellPromptFolder() : null;
            enhancedKeyboard = _screen.UsesEnhancedKeyboard;
        }

        var effectiveCwd = detectedCwd ?? promptCwd;
        var detectedTitle = TerminalTranscriptBuffer.TryExtractOscTitle(chunk);
        _hasUnsavedTranscript = true;

        _presence.OnOutput(chunk);
        var trackedAgent = _presence.ActiveAgent;
        bool statusChanged;
        lock (_screenSync)
        {
            statusChanged = _statusTracker.UpdateFromScreen(_screen, trackedAgent, WorkingDirectory);
        }

        var nextStatus = _statusTracker.Current;
        var titleChanged = !string.IsNullOrWhiteSpace(detectedTitle) &&
            !string.Equals(detectedTitle, _lastDetectedSessionTitle, StringComparison.Ordinal);
        if (titleChanged)
        {
            _lastDetectedSessionTitle = detectedTitle;
        }

        if (titleChanged || ActiveAgentType != trackedAgent || UsesEnhancedKeyboard != enhancedKeyboard || statusChanged)
        {
            _dispatcher.Invoke(() =>
            {
                if (!_closed)
                {
                    if (ActiveAgentType != trackedAgent)
                    {
                        ActiveAgentType = trackedAgent;
                    }

                    if (!Equals(SessionStatus, nextStatus))
                    {
                        SessionStatus = nextStatus;
                    }

                    if (UsesEnhancedKeyboard != enhancedKeyboard)
                    {
                        UsesEnhancedKeyboard = enhancedKeyboard;
                    }

                    if (titleChanged && detectedTitle is not null)
                    {
                        SessionTitleChanged?.Invoke(this, detectedTitle);
                    }
                }
            });
        }

        if (!string.IsNullOrWhiteSpace(effectiveCwd) &&
            !string.Equals(effectiveCwd, WorkingDirectory, StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(effectiveCwd))
        {
            _dispatcher.Invoke(() =>
            {
                WorkingDirectory = effectiveCwd;
                if (_persistGlobalSession)
                {
                    WorkingDirectoryChanged?.Invoke(this, effectiveCwd);
                }
            });
        }

        PersistBotSession(force: false);
        EmitOutput(chunk, chunkSeq, isInitialDaemonReattach);
    }

    /// <summary>
    /// A daemon session that outlived the app replays its own output as the first chunk. The transcript saved
    /// on the last shutdown is that same output, so showing both prints the history twice, and the raw replay
    /// (cursor moves, alt-screen) then lands on top of the saved text. Keep only the replay.
    /// </summary>
    private bool DropRestoredTranscriptIfReattached()
    {
        if (_reattachChecked)
        {
            return false;
        }

        _reattachChecked = true;
        if (!_session.WasReattached)
        {
            return false;
        }

        if (_session is DaemonPowerShellSession { SnapshotCols: > 0, SnapshotRows: > 0 } ds)
        {
            lock (_screenSync)
            {
                _screen.Resize(ds.SnapshotCols, ds.SnapshotRows);
            }
        }

        lock (_streamSync)
        {
            if (_restoredTranscript is not null)
            {
                _restoredTranscript = null;
            }
        }

        _transcript.Clear();
        return true;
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

    private void EmitOutput(string chunk, long chunkSeq = 0, bool isInitialDaemonReattach = false)
    {
        bool shouldEmitLive;
        lock (_streamSync)
        {
            _replay.Append(chunk);
            if (_replay.Length > ReplayMaxChars)
            {
                TrimReplayLocked(_replay, ReplayMaxChars * 3 / 4);
            }

            // Skip chunks already included in the live VT snapshot returned by AttachRendererAndTakeSnapshot.
            shouldEmitLive = _isRendererAttached && (chunkSeq == 0 || chunkSeq > _snapshotAttachedSeq);
            if (!_isRendererAttached)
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
            if (isInitialDaemonReattach && ReattachSnapshotReceived is { } snapshotHandler)
            {
                snapshotHandler.Invoke(this, (chunk, DaemonSnapshotCols, DaemonSnapshotRows, HasActiveOrDaemonAgent));
            }
            else
            {
                OutputChunkReceived?.Invoke(this, chunk);
            }
        }
    }

    private static void TrimReplayLocked(StringBuilder buffer, int targetChars)
    {
        var cut = buffer.Length - targetChars;
        if (cut <= 0)
        {
            return;
        }

        // Advance to the next newline (up to 4KB ahead) so we never slice mid-ANSI sequence or mid-line.
        var searchLimit = Math.Min(buffer.Length, cut + 4096);
        var newlineIdx = -1;
        for (var i = cut; i < searchLimit; i++)
        {
            if (buffer[i] == '\n')
            {
                newlineIdx = i + 1;
                break;
            }
        }

        if (newlineIdx > cut && newlineIdx < buffer.Length)
        {
            cut = newlineIdx;
        }
        else
        {
            var escLimit = Math.Min(buffer.Length, cut + 64);
            for (var i = cut; i < escLimit; i++)
            {
                if (buffer[i] == '\x1b')
                {
                    cut = i;
                    break;
                }
            }
        }

        if (cut < buffer.Length && char.IsLowSurrogate(buffer[cut]))
        {
            cut++;
        }

        if (cut > 0 && cut <= buffer.Length)
        {
            buffer.Remove(0, cut);
        }
    }
}
