using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Pylon.Core.Services;

namespace Pylon.Core.ViewModels.Shell;

public sealed record AgentExtensionFilterTab(
    string Key,
    string DisplayName,
    int Count,
    bool IsSelected)
{
    public string Label => $"{DisplayName} ({Count})";
    public bool IsEmpty => Count == 0 && !string.Equals(Key, "all", StringComparison.OrdinalIgnoreCase);
}

public partial class MainShellViewModel
{
    private static readonly (string Key, string DisplayName)[] SkillAgentOrder =
    [
        ("all", "전체"),
        ("shared", "공용"),
        ("claude", "Claude"),
        ("codex", "Codex"),
        ("agy", "Antigravity"),
        ("opencode", "OpenCode"),
    ];

    private static readonly (string Key, string DisplayName)[] McpAgentOrder =
    [
        ("all", "전체"),
        ("claude", "Claude"),
        ("codex", "Codex"),
        ("agy", "Antigravity"),
        ("opencode", "OpenCode"),
    ];

    private readonly List<AgentSkillItem> _allGlobalSkills = [];
    private readonly List<AgentMcpServerItem> _allGlobalMcpServers = [];

    public ObservableCollection<AgentSkillItem> GlobalSkills { get; } = [];
    public ObservableCollection<AgentMcpServerItem> GlobalMcpServers { get; } = [];
    public ObservableCollection<AgentExtensionFilterTab> SkillFilterTabs { get; } = [];
    public ObservableCollection<AgentExtensionFilterTab> McpFilterTabs { get; } = [];

    [ObservableProperty]
    private string _selectedSkillAgentFilter = "all";

    [ObservableProperty]
    private string _selectedMcpAgentFilter = "all";

    [ObservableProperty]
    private string _skillSearchText = string.Empty;

    [ObservableProperty]
    private string _mcpSearchText = string.Empty;

    public string SkillsTabHeader => $"스킬 ({_allGlobalSkills.Count})";
    public string McpTabHeader => $"MCP ({_allGlobalMcpServers.Count})";
    public bool HasGlobalSkills => GlobalSkills.Count > 0;
    public bool HasGlobalMcpServers => GlobalMcpServers.Count > 0;
    public string GlobalSkillsEmptyText =>
        _allGlobalSkills.Count == 0
            ? HasAnyInstalledExtensionAgent
                ? "설치된 에이전트의 전역 경로에 스킬이 없습니다."
                : "설치된 에이전트 CLI가 없어 스킬을 표시하지 않습니다."
            : "선택한 에이전트 또는 검색 조건에 맞는 스킬이 없습니다.";
    public string GlobalMcpEmptyText =>
        _allGlobalMcpServers.Count == 0
            ? HasAnyInstalledExtensionAgent
                ? "설치된 에이전트의 전역 설정 파일에 등록된 MCP 서버가 없습니다."
                : "설치된 에이전트 CLI가 없어 MCP 서버를 표시하지 않습니다."
            : "선택한 에이전트 또는 검색 조건에 맞는 MCP 서버가 없습니다.";

    partial void OnSkillSearchTextChanged(string value) => ApplyGlobalSkillFilter();

    partial void OnMcpSearchTextChanged(string value) => ApplyGlobalMcpFilter();

    partial void OnSelectedSkillAgentFilterChanged(string value)
    {
        RebuildSkillFilterTabs();
        ApplyGlobalSkillFilter();
    }

    partial void OnSelectedMcpAgentFilterChanged(string value)
    {
        RebuildMcpFilterTabs();
        ApplyGlobalMcpFilter();
    }

    [RelayCommand]
    public void SelectSkillAgentFilter(string? agentKey)
    {
        SelectedSkillAgentFilter = string.IsNullOrWhiteSpace(agentKey) ? "all" : agentKey.Trim().ToLowerInvariant();
    }

    [RelayCommand]
    public void SelectMcpAgentFilter(string? agentKey)
    {
        SelectedMcpAgentFilter = string.IsNullOrWhiteSpace(agentKey) ? "all" : agentKey.Trim().ToLowerInvariant();
    }

    [RelayCommand]
    public void RefreshGlobalExtensions()
    {
        _allGlobalSkills.Clear();
        _allGlobalSkills.AddRange(_agentExtensionsService.GetGlobalSkills().Where(skill => IsVisibleExtensionAgent(skill.Agent)));
        if (!IsVisibleSkillFilter(SelectedSkillAgentFilter))
        {
            SelectedSkillAgentFilter = "all";
        }

        RebuildSkillFilterTabs();
        ApplyGlobalSkillFilter();

        _allGlobalMcpServers.Clear();
        _allGlobalMcpServers.AddRange(_agentExtensionsService.GetGlobalMcpServers().Where(server => IsVisibleExtensionAgent(server.Agent)));
        if (!IsVisibleMcpFilter(SelectedMcpAgentFilter))
        {
            SelectedMcpAgentFilter = "all";
        }

        RebuildMcpFilterTabs();
        ApplyGlobalMcpFilter();

        OnPropertyChanged(nameof(SkillsTabHeader));
        OnPropertyChanged(nameof(McpTabHeader));
    }

    [RelayCommand]
    public void ToggleGlobalSkill(AgentSkillItem? skill)
    {
        if (skill is null)
        {
            return;
        }

        var result = _agentExtensionsService.SetSkillEnabled(skill, !skill.IsEnabled);
        RefreshGlobalExtensions();
        SettingsStatusMessage = result.Message;
        StatusMessage = result.Message;
    }

    [RelayCommand]
    public void DeleteGlobalSkill(AgentSkillItem? skill)
    {
        if (skill is null)
        {
            return;
        }

        var result = _agentExtensionsService.DeleteSkill(skill);
        RefreshGlobalExtensions();
        SettingsStatusMessage = result.Message;
        StatusMessage = result.Message;
    }

    [RelayCommand]
    public void ToggleGlobalMcpServer(AgentMcpServerItem? server)
    {
        if (server is null)
        {
            return;
        }

        var result = _agentExtensionsService.SetMcpServerEnabled(server, !server.IsEnabled);
        RefreshGlobalExtensions();
        SettingsStatusMessage = result.Message;
        StatusMessage = result.Message;
    }

    [RelayCommand]
    public void DeleteGlobalMcpServer(AgentMcpServerItem? server)
    {
        if (server is null)
        {
            return;
        }

        var result = _agentExtensionsService.DeleteMcpServer(server);
        RefreshGlobalExtensions();
        SettingsStatusMessage = result.Message;
        StatusMessage = result.Message;
    }

    private void RebuildSkillFilterTabs()
    {
        SkillFilterTabs.Clear();
        foreach (var (key, displayName) in SkillAgentOrder)
        {
            if (!IsVisibleSkillFilter(key))
            {
                continue;
            }

            var count = key == "all"
                ? _allGlobalSkills.Count
                : _allGlobalSkills.Count(s => string.Equals(s.Agent, key, StringComparison.OrdinalIgnoreCase));

            SkillFilterTabs.Add(new AgentExtensionFilterTab(
                Key: key,
                DisplayName: displayName,
                Count: count,
                IsSelected: string.Equals(SelectedSkillAgentFilter, key, StringComparison.OrdinalIgnoreCase)));
        }
    }

    private void RebuildMcpFilterTabs()
    {
        McpFilterTabs.Clear();
        foreach (var (key, displayName) in McpAgentOrder)
        {
            if (!IsVisibleMcpFilter(key))
            {
                continue;
            }

            var count = key == "all"
                ? _allGlobalMcpServers.Count
                : _allGlobalMcpServers.Count(m => string.Equals(m.Agent, key, StringComparison.OrdinalIgnoreCase));

            McpFilterTabs.Add(new AgentExtensionFilterTab(
                Key: key,
                DisplayName: displayName,
                Count: count,
                IsSelected: string.Equals(SelectedMcpAgentFilter, key, StringComparison.OrdinalIgnoreCase)));
        }
    }

    private void ApplyGlobalSkillFilter()
    {
        var query = SkillSearchText?.Trim() ?? string.Empty;
        var agentFilter = SelectedSkillAgentFilter;
        GlobalSkills.Clear();

        foreach (var item in _allGlobalSkills)
        {
            if (!string.Equals(agentFilter, "all", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(item.Agent, agentFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrEmpty(query)
                || item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Description.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.AgentDisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Agent.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.SkillDirectoryPath.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                GlobalSkills.Add(item);
            }
        }

        OnPropertyChanged(nameof(HasGlobalSkills));
        OnPropertyChanged(nameof(GlobalSkillsEmptyText));
    }

    private void ApplyGlobalMcpFilter()
    {
        var query = McpSearchText?.Trim() ?? string.Empty;
        var agentFilter = SelectedMcpAgentFilter;
        GlobalMcpServers.Clear();

        foreach (var item in _allGlobalMcpServers)
        {
            if (!string.Equals(agentFilter, "all", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(item.Agent, agentFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrEmpty(query)
                || item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Summary.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.AgentDisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Agent.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Transport.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.ConfigPath.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                GlobalMcpServers.Add(item);
            }
        }

        OnPropertyChanged(nameof(HasGlobalMcpServers));
        OnPropertyChanged(nameof(GlobalMcpEmptyText));
    }

    private bool HasAnyInstalledExtensionAgent =>
        SkillAgentOrder.Any(tab => tab.Key is not "all" and not "shared" && IsCliInstalled(tab.Key));

    private bool IsVisibleExtensionAgent(string agent)
    {
        if (string.Equals(agent, "shared", StringComparison.OrdinalIgnoreCase))
        {
            return HasAnyInstalledExtensionAgent;
        }

        return IsCliInstalled(agent);
    }

    private bool IsVisibleSkillFilter(string key) =>
        string.Equals(key, "all", StringComparison.OrdinalIgnoreCase)
        || (string.Equals(key, "shared", StringComparison.OrdinalIgnoreCase) && HasAnyInstalledExtensionAgent)
        || IsCliInstalled(key);

    private bool IsVisibleMcpFilter(string key) =>
        string.Equals(key, "all", StringComparison.OrdinalIgnoreCase) || IsCliInstalled(key);
}
