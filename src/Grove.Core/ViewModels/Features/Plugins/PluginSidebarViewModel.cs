using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Grove.Core.Core.Plugins;
using Grove.Core.Core.Services;

namespace Grove.Core.ViewModels.Features.Plugins;

public sealed partial class PluginItemViewModel : ObservableObject
{
    public string Id { get; }

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _version = "";
    [ObservableProperty] private string _description = "";
    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private PluginStatus _status;
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private bool _hasCard;

    public PluginItemViewModel(string id)
    {
        Id = id;
    }

    public bool IsRunning => Status == PluginStatus.Running;
    public bool IsProblem => Status is PluginStatus.Failed or PluginStatus.Unavailable;
    public bool IsBusy => Status == PluginStatus.Starting;
    public bool CanToggle => IsEnabled || Status != PluginStatus.Unavailable;
    public string ToggleToolTip => IsEnabled ? "끄기" : "켜기";
    public string VersionText => string.IsNullOrWhiteSpace(Version) ? "" : $"v{Version}";

    partial void OnStatusChanged(PluginStatus value)
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsProblem));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanToggle));
    }

    partial void OnIsEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(ToggleToolTip));
        OnPropertyChanged(nameof(CanToggle));
    }
    partial void OnVersionChanged(string value) => OnPropertyChanged(nameof(VersionText));

    public void Apply(PluginInfo info)
    {
        Name = info.Name;
        Version = info.Version;
        Description = info.Description;
        IsEnabled = info.IsEnabled;
        Status = info.Status;
        Detail = info.Detail;
        HasCard = info.HasCard;
    }
}

/// <summary>
/// View model of the sidebar "플러그인" section and of the plugin manager window.
/// It only talks to <see cref="IPluginService"/>; nothing else in the app depends on it.
/// </summary>
public sealed partial class PluginSidebarViewModel : ObservableObject, IDisposable
{
    private readonly IPluginService _service;
    private readonly IUiDispatcher _dispatcher;

    public ObservableCollection<PluginItemViewModel> Items { get; } = [];

    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _hasPlugins;
    [ObservableProperty] private int _runningCount;
    [ObservableProperty] private bool _isNodeMissing;
    [ObservableProperty] private string _nodeStatusText = "";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private PluginItemViewModel? _selectedItem;
    [ObservableProperty] private string _selectedLogs = "";

    public string PluginsDirectory => _service.PluginsDirectory;
    public string SummaryText => RunningCount > 0 ? $"{RunningCount}" : "";

    public PluginSidebarViewModel(IPluginService service, IUiDispatcher dispatcher)
    {
        _service = service;
        _dispatcher = dispatcher;
        _service.Changed += OnServiceChanged;
        Rebuild();
    }

    partial void OnRunningCountChanged(int value) => OnPropertyChanged(nameof(SummaryText));
    partial void OnSelectedItemChanged(PluginItemViewModel? value) => RefreshLogs();

    [RelayCommand]
    private void ToggleExpanded() => IsExpanded = !IsExpanded;

    [RelayCommand]
    private void Toggle(PluginItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        Message = string.Empty;
        if (!_service.SetEnabled(item.Id, !item.IsEnabled))
        {
            Message = item.IsEnabled
                ? "플러그인을 끌 수 없습니다."
                : $"'{item.Name}'을(를) 켤 수 없습니다. {item.Detail}";
        }
    }

    /// <summary>Re-checks Node.js and rescans the plugin folder (runs a process, so call off the UI thread when possible).</summary>
    [RelayCommand]
    private async Task RefreshAsync()
    {
        Message = string.Empty;
        await Task.Run(_service.Refresh).ConfigureAwait(true);
    }

    public void RefreshLogs()
    {
        var item = SelectedItem;
        SelectedLogs = item is null ? string.Empty : string.Join(Environment.NewLine, _service.GetLogs(item.Id));
    }

    private void OnServiceChanged() => _dispatcher.Invoke(Rebuild);

    private void Rebuild()
    {
        var infos = _service.Plugins;

        foreach (var stale in Items.Where(i => infos.All(p => p.Id != i.Id)).ToList())
        {
            Items.Remove(stale);
        }

        for (var index = 0; index < infos.Count; index++)
        {
            var info = infos[index];
            var existing = Items.FirstOrDefault(i => i.Id == info.Id);
            if (existing is null)
            {
                existing = new PluginItemViewModel(info.Id);
                Items.Insert(Math.Min(index, Items.Count), existing);
            }
            else
            {
                var currentIndex = Items.IndexOf(existing);
                if (currentIndex != index && index < Items.Count)
                {
                    Items.Move(currentIndex, index);
                }
            }

            existing.Apply(info);
        }

        if (SelectedItem is not null && !Items.Contains(SelectedItem))
        {
            SelectedItem = null;
        }

        HasPlugins = Items.Count > 0;
        RunningCount = Items.Count(i => i.IsRunning);

        var node = _service.Node;
        IsNodeMissing = !node.IsAvailable;
        NodeStatusText = node.IsAvailable
            ? $"{node.Message} 사용 중"
            : "Node.js가 설치되어 있지 않아 플러그인을 켤 수 없습니다. Node.js 22 이상을 설치한 뒤 새로고침해 주세요.";
    }

    public void Dispose() => _service.Changed -= OnServiceChanged;
}
