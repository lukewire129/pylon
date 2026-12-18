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
    private DateTimeOffset _lastSavedAt = DateTimeOffset.MinValue;
    private bool _hasUnsavedTranscript;
    private bool _closed;

    public bool IsAgentTerminal => _bot is not null || !string.IsNullOrWhiteSpace(_agentBadgeOverride);
    public string? BotId => _bot?.Id;
    public string? BotName => _bot?.Name;
    public string? AgentBadge => _bot?.AgentBadge ?? _agentBadgeOverride;
    public string? WorktreeId { get; }
    public string? AgentLaunchCommand { get; }
    public string Label { get; }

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
    private AgentType? _activeAgentType;

    // Screen model of the live output, so a click can be turned into keys for an agent TUI
    // (menu option -> arrows + Enter, prompt line -> caret moves).
    private readonly VtScreenBuffer _screen = new(120, 30);
    private readonly object _screenSync = new();

    public AgentType? AgentType => ActiveAgentType;
    public bool HasAgentLogo => ActiveAgentType is Core.Domain.AgentType.Claude
        or Core.Domain.AgentType.Codex
        or Core.Domain.AgentType.Agy;
    public override AgentType? TabAgentType => (FocusedPane ?? this).ActiveAgentType;
    public string PaneDisplayName => ActiveAgentType switch
    {
        Core.Domain.AgentType.Claude => "Claude Code",
        Core.Domain.AgentType.Codex => "Codex",
        Core.Domain.AgentType.Agy => "Antigravity",
        _ => string.IsNullOrWhiteSpace(ShellName) ? "PowerShell" : ShellName
    };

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
    [NotifyPropertyChangedFor(nameof(HasSplitPane))]
    [NotifyPropertyChangedFor(nameof(CanCloseSelf))]
    [NotifyPropertyChangedFor(nameof(ShowFocusedBorder))]
    private TerminalTabViewModel? _splitPaneTerminal;

    [ObservableProperty]
    private WorkspaceSplitOrientation _splitPaneOrientation = WorkspaceSplitOrientation.Horizontal;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFocusedBorder))]
    private bool _isPaneFocused = true;

    public TerminalTabViewModel? ParentPane { get; private set; }
    public TerminalTabViewModel RootTab { get; private set; }
    public TerminalTabViewModel? FocusedPane { get; private set; }

    public bool HasSplitPane => SplitPaneTerminal is not null;
    public bool IsSplitChild { get; private set; }
    public bool ShowSplitToolbar => !IsSplitChild;
    public bool CanCloseSelf => true;
    public bool ShowFocusedBorder => IsPaneFocused && RootTab.HasSplitPane;

    public event EventHandler<string>? OutputChunkReceived;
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
    private DateTimeOffset _lastAgentActivatedAt = DateTimeOffset.MinValue;
    private static readonly TimeSpan PromptResetGracePeriod = TimeSpan.FromMilliseconds(800);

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
        TerminalTabViewModel? rootTab = null)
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
        _agentBadgeOverride = string.IsNullOrWhiteSpace(overrideAgentBadge) ? null : overrideAgentBadge.Trim();
        _botSessionStore = botSessionStore;
        _persistGlobalSession = persistGlobalSession;
        _workingDirectory = workingDirectory;
        InitialWorkingDirectory = workingDirectory;
        IsSplitChild = isSplitChild;
        ParentPane = parentPane;
        RootTab = rootTab ?? this;
        if (!isSplitChild)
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
            _lastAgentActivatedAt = DateTimeOffset.UtcNow;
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

        _session.OutputReceived += OnSessionOutput;
        _session.Exited += OnSessionExited;

        StartSession();
    }

    public string AttachRendererAndTakeInitialOutput() =>
        AttachRendererAndTakeInitialOutputWithState().Output;

    public (string Output, bool IsReattach) AttachRendererAndTakeInitialOutputWithState()
    {
        lock (_streamSync)
        {
            _isRendererAttached = true;
            if (_rendererAttachedBefore)
            {
                _pendingBeforeAttach.Clear();
                // Strip terminal query sequences on reattach so historical DSR/DA/OSC queries do not
                // cause xterm.js to send synthetic escape replies into the live PTY input.
                // The view resets xterm.js first, and the capped replay may have lost the start where ConPTY
                // turned on win32-input-mode (or a TUI its mouse / paste modes): put those modes back.
                string modes;
                lock (_screenSync)
                {
                    modes = _screen.InputModes();
                }

                return (TerminalTranscriptBuffer.StripTerminalQueries(_replay.ToString()) + modes, IsReattach: true);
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

            if (_pendingBeforeAttach.Length > 0)
            {
                sb.Append(_pendingBeforeAttach);
                _pendingBeforeAttach.Clear();
            }

            // The replay already holds the pending chunks; put the restored part in front of them.
            var initial = sb.ToString();
            _replay.Clear().Append(initial);
            return (initial, IsReattach: false);
        }
    }

    public void DetachRenderer()
    {
        lock (_streamSync)
        {
            _isRendererAttached = false;
        }
    }

    private readonly StringBuilder _typedCommandBuffer = new();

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

        TrackTypedAgentCommand(data);
        return _session.SendInputAsync(data);
    }

    public Task SendCommandAsync(string command)
    {
        if (_closed || string.IsNullOrWhiteSpace(command))
        {
            return Task.CompletedTask;
        }

        TryApplyDetectedAgentFromCommand(command);
        return _session.SendCommandAsync(command);
    }

    public void UpdateDetectedAgent(AgentType? agentType)
    {
        if (agentType.HasValue)
        {
            _lastAgentActivatedAt = DateTimeOffset.UtcNow;
        }

        if (ActiveAgentType == agentType)
        {
            return;
        }

        _dispatcher.Invoke(() =>
        {
            if (!_closed)
            {
                ActiveAgentType = agentType;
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

        return ParseAgentFromCommandLine(launchCommand);
    }

    private static AgentType? ParseAgentFromCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        var trimmed = commandLine.Trim();
        var spaceIdx = trimmed.IndexOfAny([' ', '\t']);
        var firstToken = (spaceIdx > 0 ? trimmed[..spaceIdx] : trimmed).Trim('"', '\'').ToLowerInvariant();
        if (firstToken.EndsWith(".exe", StringComparison.Ordinal) || firstToken.EndsWith(".cmd", StringComparison.Ordinal))
        {
            firstToken = firstToken[..^4];
        }

        return firstToken switch
        {
            "claude" => Core.Domain.AgentType.Claude,
            "codex" => Core.Domain.AgentType.Codex,
            "agy" or "antigravity" => Core.Domain.AgentType.Agy,
            _ => null
        };
    }

    private void TrackTypedAgentCommand(string data)
    {
        // Ignore escape sequences (arrow keys, home/end, etc.) so they don't corrupt the typed buffer.
        if (data.Contains('\x1b'))
        {
            _typedCommandBuffer.Clear();
            return;
        }

        foreach (var ch in data)
        {
            if (ch is '\r' or '\n')
            {
                var line = _typedCommandBuffer.ToString();
                _typedCommandBuffer.Clear();
                TryApplyDetectedAgentFromCommand(line);
            }
            else if (ch == '\b' || ch == '\x7f')
            {
                if (_typedCommandBuffer.Length > 0)
                {
                    _typedCommandBuffer.Length--;
                }
            }
            else if (ch == '\x03' || ch == '\t')
            {
                _typedCommandBuffer.Clear();
            }
            else if (!char.IsControl(ch) && _typedCommandBuffer.Length < 128)
            {
                _typedCommandBuffer.Append(ch);
            }
        }
    }

    private void TryApplyDetectedAgentFromCommand(string? commandLine)
    {
        var detected = ParseAgentFromCommandLine(commandLine);
        if (detected.HasValue)
        {
            UpdateDetectedAgent(detected.Value);
        }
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
            _session.OutputReceived -= OnSessionOutput;
            _session.Exited -= OnSessionExited;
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
        _session.OutputReceived += OnSessionOutput;
        _session.Exited += OnSessionExited;
        StartSession();

        SplitPaneTerminal?.RestartSession();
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
            Title = string.IsNullOrWhiteSpace(WorktreeId)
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

    private IEnumerable<TerminalTabViewModel> EnumeratePanes()
    {
        var current = this;
        while (current is not null)
        {
            yield return current;
            current = current.SplitPaneTerminal;
        }
    }

    private void RefreshAllPaneStates()
    {
        foreach (var pane in RootTab.EnumeratePanes())
        {
            pane.OnPropertyChanged(nameof(ShowFocusedBorder));
            pane.OnPropertyChanged(nameof(CanCloseSelf));
        }
    }

    [RelayCommand]
    public void SplitHorizontal()
    {
        OpenOrSwitchSplitPane(WorkspaceSplitOrientation.Horizontal);
    }

    [RelayCommand]
    public void SplitVertical()
    {
        OpenOrSwitchSplitPane(WorkspaceSplitOrientation.Vertical);
    }

    [RelayCommand]
    public void CloseCurrentPane()
    {
        if (IsSplitChild && ParentPane is not null)
        {
            ParentPane.CloseDirectChildPane(promoteGrandChild: true);
            return;
        }

        if (SplitPaneTerminal is not null)
        {
            var nextRoot = SplitPaneTerminal;
            SplitPaneTerminal = null;
            nextRoot.PromoteToRoot();
            PromoteChildToRootRequested?.Invoke(this, nextRoot);
            CloseSelfOnly();
            return;
        }

        // Closing ends the session, agent included, the same as the tab's close button.
        RequestTabNavigation("closeTab");
    }

    public (TerminalTabViewModel? Parent, TerminalTabViewModel? NextChild, WorkspaceSplitOrientation Orientation, bool WasRootWithChild) DetachSelfForPopout()
    {
        var orientation = SplitPaneOrientation;
        if (IsSplitChild && ParentPane is not null)
        {
            var parent = ParentPane;
            var grandChild = SplitPaneTerminal;
            var parentOrientation = parent.SplitPaneOrientation;
            SplitPaneTerminal = null;
            ParentPane = null;

            if (grandChild is not null)
            {
                grandChild.ParentPane = parent;
                parent.SplitPaneTerminal = grandChild;
            }
            else
            {
                parent.SplitPaneTerminal = null;
            }

            IsSplitChild = false;
            RootTab = this;
            SetFocusedPane(this);
            parent.RootTab.SetFocusedPane(grandChild ?? parent);
            parent.RootTab.RefreshAllPaneStates();
            parent.RootTab.SplitPaneChanged?.Invoke(parent.RootTab, EventArgs.Empty);
            RefreshAllPaneStates();
            return (parent, grandChild, parentOrientation, false);
        }

        if (SplitPaneTerminal is not null)
        {
            var nextRoot = SplitPaneTerminal;
            SplitPaneTerminal = null;
            nextRoot.PromoteToRoot();
            PromoteChildToRootRequested?.Invoke(this, nextRoot);
            IsSplitChild = false;
            ParentPane = null;
            RootTab = this;
            SetFocusedPane(this);
            RefreshAllPaneStates();
            return (nextRoot, null, orientation, true);
        }

        return (null, null, orientation, false);
    }

    public void ReattachToParentPane(TerminalTabViewModel parent, WorkspaceSplitOrientation orientation)
    {
        var currentTail = parent;
        while (currentTail.SplitPaneTerminal is not null)
        {
            currentTail = currentTail.SplitPaneTerminal;
        }

        currentTail.SplitPaneOrientation = orientation;
        IsSplitChild = true;
        ParentPane = currentTail;
        foreach (var pane in EnumeratePanes())
        {
            pane.RootTab = parent.RootTab;
        }
        currentTail.SplitPaneTerminal = this;

        parent.RootTab.SetFocusedPane(this);
        parent.RootTab.RefreshAllPaneStates();
        parent.RootTab.SplitPaneChanged?.Invoke(parent.RootTab, EventArgs.Empty);
    }

    internal void PromoteToRoot()
    {
        IsSplitChild = false;
        ParentPane = null;
        foreach (var pane in EnumeratePanes())
        {
            pane.RootTab = this;
        }

        SetFocusedPane(this);
        RefreshAllPaneStates();
        OnPropertyChanged(nameof(ShowSplitToolbar));
        SyncRootTabHeader();
    }

    private void CloseSelfOnly()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        PersistBotSession(force: true);
        _session.OutputReceived -= OnSessionOutput;
        _session.Exited -= OnSessionExited;
        EndSessionOnClose();
    }

    public void CloseSplitPane()
    {
        CloseDirectChildPane(promoteGrandChild: false);
    }

    private void CloseDirectChildPane(bool promoteGrandChild)
    {
        if (SplitPaneTerminal is null)
        {
            return;
        }

        var child = SplitPaneTerminal;
        child.ParentPane = null;

        if (promoteGrandChild && child.SplitPaneTerminal is not null)
        {
            var grandChild = child.SplitPaneTerminal;
            child.SplitPaneTerminal = null;
            grandChild.ParentPane = this;
            SplitPaneTerminal = grandChild;
            child.CloseSelfOnly();

            RootTab.SetFocusedPane(grandChild);
            RefreshAllPaneStates();
            RootTab.SplitPaneChanged?.Invoke(RootTab, EventArgs.Empty);
            grandChild.RequestTerminalFocus();
            return;
        }

        SplitPaneTerminal = null;
        child.OnClosed();
        RootTab.SetFocusedPane(this);
        RefreshAllPaneStates();
        RootTab.SplitPaneChanged?.Invoke(RootTab, EventArgs.Empty);
        RequestTerminalFocus();
    }

    public void RestoreSplitPane(
        WorkspaceSplitOrientation orientation,
        string? workingDirectory = null,
        string? startupCommand = null,
        string? initialSessionId = null)
    {
        if (IsSplitChild)
        {
            return;
        }

        var targetDir = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
            ? workingDirectory
            : WorkingDirectory;

        OpenOrSwitchSplitPane(orientation, targetDir, startupCommand, initialSessionId, notify: false);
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

    private void OpenOrSwitchSplitPane(
        WorkspaceSplitOrientation orientation,
        string? workingDirectoryOverride = null,
        string? startupCommand = null,
        string? initialSessionId = null,
        bool notify = true)
    {
        var targetDir = !string.IsNullOrWhiteSpace(workingDirectoryOverride)
            ? workingDirectoryOverride
            : ResolveCurrentWorkingDirectory();

        // If this pane is already split, delegate further splitting to its child so repeated splits keep subdividing
        // while still inheriting the path of the pane the user split from.
        if (SplitPaneTerminal is not null)
        {
            SplitPaneTerminal.OpenOrSwitchSplitPane(orientation, targetDir, startupCommand, initialSessionId, notify);
            return;
        }

        SplitPaneOrientation = orientation;
        var child = new TerminalTabViewModel(
            $"{TabKey}:split",
            $"{Title} (분할)",
            targetDir,
            _sessionFactory,
            _dispatcher,
            _environmentVariables,
            bot: null,
            label: $"{Label} (분할)",
            botSessionStore: null,
            restoredSession: null,
            worktreeId: WorktreeId,
            persistGlobalSession: false,
            overrideLaunchCommand: startupCommand,
            initialSessionId: initialSessionId,
            isSplitChild: true,
            parentPane: this,
            rootTab: RootTab);

        SplitPaneTerminal = child;
        RootTab.SetFocusedPane(child);
        RefreshAllPaneStates();

        if (notify)
        {
            RootTab.SplitPaneChanged?.Invoke(RootTab, EventArgs.Empty);
        }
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

        if (SplitPaneTerminal is not null)
        {
            var child = SplitPaneTerminal;
            SplitPaneTerminal = null;
            child.ParentPane = null;
            if (detachOnly)
            {
                child.DetachForShutdown();
            }
            else
            {
                child.OnClosed();
            }
        }

        PersistBotSession(force: true);

        _session.OutputReceived -= OnSessionOutput;
        _session.Exited -= OnSessionExited;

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
    /// The user closed this terminal: end its session, unless another window (the TUI, another tab)
    /// still shows the same daemon session. Then only this view lets go and the other keeps working.
    /// </summary>
    private void EndSessionOnClose()
    {
        if (_session is not DaemonPowerShellSession daemonSession)
        {
            _session.Dispose();
            return;
        }

        _ = Task.Run(async () =>
        {
            var sessions = await PylonTerminalDaemonClient.ListSessionsAsync(timeoutMs: 600);
            var info = sessions.FirstOrDefault(s => string.Equals(s.SessionKey, daemonSession.SessionKey, StringComparison.Ordinal));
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
                        if (daemonActiveAgent.HasValue && !ActiveAgentType.HasValue)
                        {
                            _lastAgentActivatedAt = DateTimeOffset.UtcNow;
                            ActiveAgentType = daemonActiveAgent.Value;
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

        DropRestoredTranscriptIfReattached();
        var detectedCwd = _transcript.Append(chunk);
        string? promptCwd;
        lock (_screenSync)
        {
            _screen.Feed(chunk);
            promptCwd = detectedCwd is null ? _screen.ShellPromptFolder() : null;
        }

        var effectiveCwd = detectedCwd ?? promptCwd;
        var detectedTitle = TerminalTranscriptBuffer.TryExtractOscTitle(chunk);
        _hasUnsavedTranscript = true;

        if (!string.IsNullOrWhiteSpace(detectedTitle) &&
            !string.Equals(detectedTitle, _lastDetectedSessionTitle, StringComparison.Ordinal))
        {
            _lastDetectedSessionTitle = detectedTitle;
            var titleAgent = TerminalTranscriptBuffer.TryDetectAgentFromTitle(detectedTitle);
            _dispatcher.Invoke(() =>
            {
                if (!_closed)
                {
                    if (titleAgent.HasValue)
                    {
                        _lastAgentActivatedAt = DateTimeOffset.UtcNow;
                        ActiveAgentType = titleAgent.Value;
                    }
                    SessionTitleChanged?.Invoke(this, detectedTitle);
                }
            });
        }
        else if (ActiveAgentType.HasValue &&
                 (DateTimeOffset.UtcNow - _lastAgentActivatedAt) >= PromptResetGracePeriod &&
                 (TerminalTranscriptBuffer.IsShellResetOscTitle(chunk) || TerminalTranscriptBuffer.LooksLikePowerShellPrompt(chunk)))
        {
            UpdateDetectedAgent(null);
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
        EmitOutput(chunk);
    }

    /// <summary>
    /// A daemon session that outlived the app replays its own output as the first chunk. The transcript saved
    /// on the last shutdown is that same output, so showing both prints the history twice, and the raw replay
    /// (cursor moves, alt-screen) then lands on top of the saved text. Keep only the replay.
    /// </summary>
    private void DropRestoredTranscriptIfReattached()
    {
        if (_reattachChecked)
        {
            return;
        }

        _reattachChecked = true;
        if (!_session.WasReattached)
        {
            return;
        }

        lock (_streamSync)
        {
            if (_restoredTranscript is null)
            {
                return; // already shown: the view attached before the session finished connecting
            }

            _restoredTranscript = null;
        }

        _transcript.Clear();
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
            _replay.Append(chunk);
            if (_replay.Length > ReplayMaxChars)
            {
                TrimReplayLocked(_replay, ReplayMaxChars * 3 / 4);
            }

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
