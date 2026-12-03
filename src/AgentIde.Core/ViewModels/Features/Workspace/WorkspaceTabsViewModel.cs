using System.Collections.ObjectModel;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.Core.Services;
using AgentIde.Core.Core.Workers;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentIde.Core.ViewModels.Features.Workspace;

public sealed partial class WorkspaceTabsViewModel : ObservableObject
{
    private readonly IPowerShellSessionFactory _sessionFactory;
    private readonly IUiDispatcher _dispatcher;
    private readonly IMarkdownRenderService _markdownRenderer;
    private readonly ILocalApiInfo _localApiInfo;
    private readonly IFileSystemService _fileSystem;
    private readonly IThemeService _themeService;
    private readonly IBotSessionStore? _botSessionStore;
    private readonly IBotHarnessService? _botHarnessService;

    public ObservableCollection<WorkspaceTabViewModel> Tabs { get; } = [];

    [ObservableProperty]
    private WorkspaceTabViewModel? _activeTab;

    public event EventHandler<string>? FileSaved;
    public event EventHandler? TabsChanged;
    public event EventHandler<(string BotId, string WorkingDirectory)>? BotWorkingDirectoryChanged;

    public WorkspaceTabsViewModel(
        IPowerShellSessionFactory sessionFactory,
        IUiDispatcher dispatcher,
        IMarkdownRenderService markdownRenderer,
        ILocalApiInfo localApiInfo,
        IFileSystemService? fileSystem = null,
        IThemeService? themeService = null,
        IBotSessionStore? botSessionStore = null,
        IBotHarnessService? botHarnessService = null)
    {
        _sessionFactory = sessionFactory;
        _dispatcher = dispatcher;
        _markdownRenderer = markdownRenderer;
        _localApiInfo = localApiInfo;
        _fileSystem = fileSystem ?? new FileSystemService();
        _themeService = themeService ?? new ThemeService();
        _botSessionStore = botSessionStore;
        _botHarnessService = botHarnessService;

        _themeService.ThemeChanged += OnThemeChanged;
    }

    partial void OnActiveTabChanged(WorkspaceTabViewModel? value)
    {
        TabsChanged?.Invoke(this, EventArgs.Empty);
    }

    public TicketGraphTabViewModel OpenOrFocusTicketGraph(
        TicketGraphSnapshot snapshot,
        Action<string> onApproveTicket,
        Action<string> onWorktreeSelected,
        Action<string, string?> onOpenAgentTerminal,
        Action<string, string> onOpenPowerShell,
        Action<string>? onResumeWorktreeTerminal = null)
    {
        var key = $"graph:{snapshot.TicketId}";
        if (FindTab<TicketGraphTabViewModel>(key) is { } existing)
        {
            existing.UpdateSnapshot(snapshot);
            ActiveTab = existing;
            return existing;
        }

        var tab = new TicketGraphTabViewModel(
            snapshot,
            onApproveTicket,
            onWorktreeSelected,
            onOpenAgentTerminal,
            onOpenPowerShell,
            onResumeWorktreeTerminal);

        Tabs.Add(tab);
        ActiveTab = tab;
        return tab;
    }

    public WorkflowProcessTabViewModel OpenOrFocusWorkflowProcess(
        IWorkspaceStateService workspaceState,
        Action<string> onOpenBot,
        Action onOpenWorkflowDocument,
        Action<string>? onStatusNotice = null)
    {
        if (FindTab<WorkflowProcessTabViewModel>(WorkflowProcessTabViewModel.DefaultTabKey) is { } existing)
        {
            existing.RefreshFromState();
            ActiveTab = existing;
            return existing;
        }

        var tab = new WorkflowProcessTabViewModel(
            workspaceState,
            onOpenBot,
            onOpenWorkflowDocument,
            onStatusNotice);

        Tabs.Add(tab);
        ActiveTab = tab;
        TabsChanged?.Invoke(this, EventArgs.Empty);
        return tab;
    }

    public void RefreshOpenWorkflowTabs()
    {
        foreach (var tab in Tabs.OfType<WorkflowProcessTabViewModel>())
        {
            tab.RefreshFromState();
        }
    }

    public void RefreshOpenTicketGraphs(Func<string, TicketGraphSnapshot?> snapshotLookup)
    {
        foreach (var tab in Tabs.OfType<TicketGraphTabViewModel>())
        {
            var updated = snapshotLookup(tab.TicketId);
            if (updated is not null)
            {
                tab.UpdateSnapshot(updated);
            }
        }
    }

    public TerminalTabViewModel OpenOrFocusAgentTerminal(
        BotModel bot,
        IReadOnlyList<ProjectModel> registeredProjects,
        string workingDirectory,
        WorktreeModel? worktree = null)
    {
        var isWorktreeContext = worktree is not null;
        var key = isWorktreeContext
            ? $"agent-term:{bot.Id}@{worktree!.Id}"
            : $"agent-term:{bot.Id}";

        if (FindTab<TerminalTabViewModel>(key) is { } existing)
        {
            ActiveTab = existing;
            return existing;
        }

        var savedSession = isWorktreeContext ? null : _botSessionStore?.Load(bot);
        var effectiveWorkingDir = ResolveEffectiveAgentWorkingDirectory(
            bot,
            savedSession,
            workingDirectory,
            worktree);

        var projectSummary = string.Join(";", registeredProjects.Select(p => $"{p.Name}={p.RootPath}"));
        var apiUrl = string.IsNullOrWhiteSpace(_localApiInfo.BaseUrl)
            ? "http://127.0.0.1:0"
            : _localApiInfo.BaseUrl;

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AGENTIDE_API"] = apiUrl,
            ["AGENTIDE_TOKEN"] = _localApiInfo.SessionToken,
            ["AGENTIDE_BOT"] = bot.Id,
            ["AGENTIDE_BOT_NAME"] = bot.Name,
            ["AGENTIDE_AGENT"] = bot.AgentBadge,
            ["AGENTIDE_BOT_HARNESS"] = bot.HarnessPath,
            ["AGENTIDE_PROJECTS"] = projectSummary
        };

        if (worktree is not null)
        {
            env["AGENTIDE_WORKTREE_ID"] = worktree.Id;
            env["AGENTIDE_WORKTREE_NAME"] = worktree.Name;
            env["AGENTIDE_WORKTREE_PATH"] = worktree.Path;
            env["AGENTIDE_WORKTREE_BRANCH"] = worktree.BranchName;
        }

        var title = worktree is not null
            ? $"봇 · {bot.Name} ({worktree.Name})"
            : $"봇 · {bot.Name}";

        var label = worktree is not null
            ? $"{bot.Name} ({worktree.Name})"
            : bot.Name;

        var persistGlobalSession = !isWorktreeContext;
        var tab = new TerminalTabViewModel(
            key,
            title,
            effectiveWorkingDir,
            _sessionFactory,
            _dispatcher,
            env,
            bot,
            label: label,
            botSessionStore: persistGlobalSession ? _botSessionStore : null,
            restoredSession: savedSession,
            worktreeId: worktree?.Id,
            persistGlobalSession: persistGlobalSession);

        if (persistGlobalSession)
        {
            tab.WorkingDirectoryChanged += (_, newDir) =>
            {
                BotWorkingDirectoryChanged?.Invoke(this, (bot.Id, newDir));
            };
        }

        Tabs.Add(tab);
        ActiveTab = tab;
        TabsChanged?.Invoke(this, EventArgs.Empty);
        return tab;
    }

    public TerminalTabViewModel OpenOrFocusWorktreeResumeTerminal(
        WorktreeModel worktree,
        AgentType agentType,
        BotModel? bot,
        IReadOnlyList<ProjectModel> registeredProjects,
        string fallbackWorkingDirectory)
    {
        var launchCommand = AgentTypeMetadata.GetResumeLaunchCommand(agentType, worktree.RunSessionId);
        var key = $"wt-resume:{worktree.Id}";

        if (FindTab<TerminalTabViewModel>(key) is { } existing)
        {
            if (string.Equals(existing.AgentLaunchCommand, launchCommand, StringComparison.Ordinal))
            {
                ActiveTab = existing;
                return existing;
            }

            CloseTab(existing);
        }

        var effectiveWorkingDir = !string.IsNullOrWhiteSpace(worktree.Path) && Directory.Exists(worktree.Path)
            ? worktree.Path
            : (Directory.Exists(fallbackWorkingDirectory)
                ? fallbackWorkingDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        var projectSummary = string.Join(";", registeredProjects.Select(p => $"{p.Name}={p.RootPath}"));
        var apiUrl = string.IsNullOrWhiteSpace(_localApiInfo.BaseUrl)
            ? "http://127.0.0.1:0"
            : _localApiInfo.BaseUrl;
        var agentBadge = AgentTypeMetadata.ToBadgeText(agentType);

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AGENTIDE_API"] = apiUrl,
            ["AGENTIDE_TOKEN"] = _localApiInfo.SessionToken,
            ["AGENTIDE_AGENT"] = agentBadge,
            ["AGENTIDE_PROJECTS"] = projectSummary,
            ["AGENTIDE_WORKTREE_ID"] = worktree.Id,
            ["AGENTIDE_WORKTREE_NAME"] = worktree.Name,
            ["AGENTIDE_WORKTREE_PATH"] = worktree.Path,
            ["AGENTIDE_WORKTREE_BRANCH"] = worktree.BranchName,
            ["AGENTIDE_TICKET_ID"] = worktree.TicketId
        };

        if (bot is not null)
        {
            env["AGENTIDE_BOT"] = bot.Id;
            env["AGENTIDE_BOT_NAME"] = bot.Name;
            env["AGENTIDE_BOT_HARNESS"] = bot.HarnessPath;
        }

        if (!string.IsNullOrWhiteSpace(worktree.RunSessionId))
        {
            env["AGENTIDE_SESSION_ID"] = worktree.RunSessionId;
        }

        var title = $"이어하기 · {worktree.Name} ({agentBadge})";
        var tab = new TerminalTabViewModel(
            key,
            title,
            effectiveWorkingDir,
            _sessionFactory,
            _dispatcher,
            env,
            bot: bot,
            label: $"{worktree.Name} ({agentBadge})",
            botSessionStore: null,
            restoredSession: null,
            worktreeId: worktree.Id,
            persistGlobalSession: false,
            overrideLaunchCommand: launchCommand,
            overrideAgentBadge: agentBadge,
            initialSessionId: worktree.RunSessionId);

        Tabs.Add(tab);
        ActiveTab = tab;
        TabsChanged?.Invoke(this, EventArgs.Empty);
        return tab;
    }

    public TerminalTabViewModel OpenOrFocusPowerShell(string workingDirectory, string label)
    {
        var normalized = workingDirectory.Trim();
        var key = $"pwsh:{normalized.ToLowerInvariant()}";
        if (FindTab<TerminalTabViewModel>(key) is { } existing)
        {
            ActiveTab = existing;
            return existing;
        }

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AGENTIDE_WORKDIR"] = normalized
        };

        var tab = new TerminalTabViewModel(
            key,
            $"PS · {label}",
            normalized,
            _sessionFactory,
            _dispatcher,
            env,
            bot: null,
            label: label);

        Tabs.Add(tab);
        ActiveTab = tab;
        TabsChanged?.Invoke(this, EventArgs.Empty);
        return tab;
    }

    public WorkspaceTabViewModel OpenOrFocusFile(
        FileTreeNode node,
        string content,
        bool isForcedReadOnly = false,
        string? readOnlyReason = null)
    {
        var isMarkdown = string.Equals(node.Extension, ".md", StringComparison.OrdinalIgnoreCase);
        var key = $"{(isMarkdown ? "md" : "code")}:{node.WorktreeId}:{node.RelativePath}".ToLowerInvariant();

        if (isMarkdown)
        {
            if (FindTab<MarkdownViewerTabViewModel>(key) is { } existingMd)
            {
                existingMd.ReloadFromDiskContent(content, isForcedReadOnly, readOnlyReason);
                ActiveTab = existingMd;
                return existingMd;
            }

            var mdTab = new MarkdownViewerTabViewModel(
                key,
                node.Name,
                node.FullPath,
                content,
                node.IsVirtual,
                _markdownRenderer,
                _fileSystem,
                _themeService.CurrentTheme,
                isForcedReadOnly,
                readOnlyReason);
            mdTab.FileSaved += (_, savedPath) => FileSaved?.Invoke(this, savedPath);
            Tabs.Add(mdTab);
            ActiveTab = mdTab;
            return mdTab;
        }

        if (FindTab<CodeViewerTabViewModel>(key) is { } existingCode)
        {
            existingCode.ReloadFromDiskContent(content, isForcedReadOnly, readOnlyReason);
            ActiveTab = existingCode;
            return existingCode;
        }

        var codeTab = new CodeViewerTabViewModel(
            key,
            node.Name,
            node.FullPath,
            node.Extension,
            content,
            node.IsVirtual,
            _fileSystem,
            isForcedReadOnly,
            readOnlyReason);
        codeTab.FileSaved += (_, savedPath) => FileSaved?.Invoke(this, savedPath);
        Tabs.Add(codeTab);
        ActiveTab = codeTab;
        return codeTab;
    }

    public GitDiffTabViewModel OpenOrFocusDiff(GitFileChange change, DiffDocument document)
    {
        var key = $"diff:{change.WorktreeId}:{change.RelativePath}".ToLowerInvariant();
        var fileName = Path.GetFileName(change.RelativePath);

        if (FindTab<GitDiffTabViewModel>(key) is { } existing)
        {
            var index = Tabs.IndexOf(existing);
            var replacement = new GitDiffTabViewModel(key, fileName, document)
            {
                IsSideBySide = existing.IsSideBySide
            };
            Tabs[index] = replacement;
            ActiveTab = replacement;
            return replacement;
        }

        var diffTab = new GitDiffTabViewModel(key, fileName, document);
        Tabs.Add(diffTab);
        ActiveTab = diffTab;
        return diffTab;
    }

    [RelayCommand]
    public void CloseTab(WorkspaceTabViewModel? tab)
    {
        if (tab is null)
        {
            return;
        }

        var index = Tabs.IndexOf(tab);
        if (index < 0)
        {
            return;
        }

        tab.OnClosed();
        Tabs.RemoveAt(index);

        if (ReferenceEquals(ActiveTab, tab))
        {
            ActiveTab = Tabs.Count > 0
                ? Tabs[Math.Min(index, Tabs.Count - 1)]
                : null;
        }

        TabsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void FocusTabByKey(string? tabKey)
    {
        if (string.IsNullOrWhiteSpace(tabKey))
        {
            return;
        }

        var match = Tabs.FirstOrDefault(t => string.Equals(t.TabKey, tabKey, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            ActiveTab = match;
        }
    }

    public List<PersistedTabEntry> CapturePersistedTabs()
    {
        var entries = new List<PersistedTabEntry>();
        foreach (var tab in Tabs)
        {
            if (tab is TerminalTabViewModel termTab)
            {
                if (termTab.IsAgentTerminal && !string.IsNullOrWhiteSpace(termTab.BotId))
                {
                    entries.Add(new PersistedTabEntry(
                        termTab.TabKey,
                        PersistedTabKind.AgentTerminal,
                        termTab.Title,
                        BotId: termTab.BotId,
                        WorkingDirectory: termTab.WorkingDirectory,
                        Label: termTab.Label));
                }
                else
                {
                    entries.Add(new PersistedTabEntry(
                        termTab.TabKey,
                        PersistedTabKind.PowerShellTerminal,
                        termTab.Title,
                        WorkingDirectory: termTab.WorkingDirectory,
                        Label: termTab.Label));
                }
            }
            else if (tab is TicketGraphTabViewModel graphTab)
            {
                entries.Add(new PersistedTabEntry(
                    graphTab.TabKey,
                    PersistedTabKind.TicketGraph,
                    graphTab.Title,
                    TicketId: graphTab.TicketId));
            }
            else if (tab is WorkflowProcessTabViewModel workflowTab)
            {
                entries.Add(new PersistedTabEntry(
                    workflowTab.TabKey,
                    PersistedTabKind.WorkflowProcess,
                    workflowTab.Title));
            }
        }

        return entries;
    }

    public void PersistAllBotSessions()
    {
        foreach (var termTab in Tabs.OfType<TerminalTabViewModel>())
        {
            termTab.PersistBotSession(force: true);
        }
    }

    public void CloseAll()
    {
        foreach (var tab in Tabs.ToList())
        {
            tab.OnClosed();
        }

        Tabs.Clear();
        ActiveTab = null;
    }

    private string ResolveEffectiveAgentWorkingDirectory(
        BotModel bot,
        BotSessionState? savedSession,
        string fallbackWorkingDirectory,
        WorktreeModel? worktree)
    {
        if (worktree is not null &&
            !string.IsNullOrWhiteSpace(worktree.Path) &&
            Directory.Exists(worktree.Path))
        {
            return worktree.Path;
        }

        return ResolveBotWorkingDirectory(bot, savedSession, fallbackWorkingDirectory);
    }

    private string ResolveBotWorkingDirectory(
        BotModel bot,
        BotSessionState? savedSession,
        string fallbackWorkingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(savedSession?.LastWorkingDirectory) &&
            Directory.Exists(savedSession.LastWorkingDirectory))
        {
            return savedSession.LastWorkingDirectory;
        }

        if (!string.IsNullOrWhiteSpace(bot.LastWorkingDirectory) &&
            Directory.Exists(bot.LastWorkingDirectory))
        {
            return bot.LastWorkingDirectory;
        }

        if (!string.IsNullOrWhiteSpace(bot.HarnessPath))
        {
            try
            {
                if (_botHarnessService is not null)
                {
                    var scaffold = _botHarnessService.ScaffoldHarness(bot);
                    if (Directory.Exists(scaffold.HarnessPath))
                    {
                        return scaffold.HarnessPath;
                    }
                }
                else if (Directory.Exists(bot.HarnessPath))
                {
                    return bot.HarnessPath;
                }
            }
            catch
            {
                // Fall back to project directory if harness path is not writable.
            }
        }

        return Directory.Exists(fallbackWorkingDirectory)
            ? fallbackWorkingDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private void OnThemeChanged(object? sender, AppThemeMode theme)
    {
        foreach (var mdTab in Tabs.OfType<MarkdownViewerTabViewModel>())
        {
            mdTab.ApplyTheme(theme);
        }
    }

    private T? FindTab<T>(string key) where T : WorkspaceTabViewModel
    {
        return Tabs
            .OfType<T>()
            .FirstOrDefault(t => string.Equals(t.TabKey, key, StringComparison.OrdinalIgnoreCase));
    }
}
