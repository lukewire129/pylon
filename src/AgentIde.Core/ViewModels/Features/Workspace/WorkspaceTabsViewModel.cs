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

    public ObservableCollection<WorkspaceTabViewModel> Tabs { get; } = [];

    [ObservableProperty]
    private WorkspaceTabViewModel? _activeTab;

    public event EventHandler<string>? FileSaved;

    public WorkspaceTabsViewModel(
        IPowerShellSessionFactory sessionFactory,
        IUiDispatcher dispatcher,
        IMarkdownRenderService markdownRenderer,
        ILocalApiInfo localApiInfo,
        IFileSystemService? fileSystem = null,
        IThemeService? themeService = null)
    {
        _sessionFactory = sessionFactory;
        _dispatcher = dispatcher;
        _markdownRenderer = markdownRenderer;
        _localApiInfo = localApiInfo;
        _fileSystem = fileSystem ?? new FileSystemService();
        _themeService = themeService ?? new ThemeService();

        _themeService.ThemeChanged += OnThemeChanged;
    }

    public JobGraphTabViewModel OpenOrFocusJobGraph(
        JobGraphSnapshot snapshot,
        Action<string> onApproveJob,
        Action<string> onWorktreeSelected,
        Action<string> onOpenAgentTerminal,
        Action<string, string> onOpenPowerShell)
    {
        var key = $"graph:{snapshot.JobId}";
        if (FindTab<JobGraphTabViewModel>(key) is { } existing)
        {
            existing.UpdateSnapshot(snapshot);
            ActiveTab = existing;
            return existing;
        }

        var tab = new JobGraphTabViewModel(
            snapshot,
            onApproveJob,
            onWorktreeSelected,
            onOpenAgentTerminal,
            onOpenPowerShell);

        Tabs.Add(tab);
        ActiveTab = tab;
        return tab;
    }

    public void RefreshOpenJobGraphs(Func<string, JobGraphSnapshot?> snapshotLookup)
    {
        foreach (var tab in Tabs.OfType<JobGraphTabViewModel>())
        {
            var updated = snapshotLookup(tab.JobId);
            if (updated is not null)
            {
                tab.UpdateSnapshot(updated);
            }
        }
    }

    public TerminalTabViewModel OpenOrFocusAgentTerminal(
        BotModel bot,
        IReadOnlyList<ProjectModel> registeredProjects,
        string workingDirectory)
    {
        var key = $"agent-term:{bot.Id}";
        if (FindTab<TerminalTabViewModel>(key) is { } existing)
        {
            ActiveTab = existing;
            return existing;
        }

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

        var contextSummary = $"연결 에이전트: {bot.AgentBadge} · 등록 프로젝트 {registeredProjects.Count}개 · API {apiUrl}";
        var tab = new TerminalTabViewModel(
            key,
            $"봇 · {bot.Name}",
            workingDirectory,
            _sessionFactory,
            _dispatcher,
            env,
            bot,
            contextSummary);

        Tabs.Add(tab);
        ActiveTab = tab;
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
            env);

        Tabs.Add(tab);
        ActiveTab = tab;
        return tab;
    }

    public WorkspaceTabViewModel OpenOrFocusFile(FileTreeNode node, string content)
    {
        var isMarkdown = string.Equals(node.Extension, ".md", StringComparison.OrdinalIgnoreCase);
        var key = $"{(isMarkdown ? "md" : "code")}:{node.WorktreeId}:{node.RelativePath}".ToLowerInvariant();

        if (isMarkdown)
        {
            if (FindTab<MarkdownViewerTabViewModel>(key) is { } existingMd)
            {
                existingMd.ReloadFromDiskContent(content);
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
                _themeService.CurrentTheme);
            mdTab.FileSaved += (_, savedPath) => FileSaved?.Invoke(this, savedPath);
            Tabs.Add(mdTab);
            ActiveTab = mdTab;
            return mdTab;
        }

        if (FindTab<CodeViewerTabViewModel>(key) is { } existingCode)
        {
            existingCode.Content = content;
            ActiveTab = existingCode;
            return existingCode;
        }

        var codeTab = new CodeViewerTabViewModel(key, node.Name, node.FullPath, node.Extension, content);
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
