using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Pylon.Core.Plugins;
using Pylon.Core.Services;

namespace Pylon.Core.ViewModels.Features.Plugins;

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
    [ObservableProperty] private string _toolText = "";
    [ObservableProperty] private int _badgeCount;

    public PluginItemViewModel(string id)
    {
        Id = id;
    }

    public bool IsRunning => Status == PluginStatus.Running;
    public bool IsProblem => Status is PluginStatus.Failed or PluginStatus.Unavailable;
    public bool NeedsSetup => Status == PluginStatus.NeedsSetup;
    public bool HasToolText => !string.IsNullOrWhiteSpace(ToolText);
    public bool IsBusy => Status == PluginStatus.Starting;
    public bool CanToggle => IsEnabled || Status != PluginStatus.Unavailable;
    public string ToggleToolTip => IsEnabled ? "끄기" : "켜기";
    public string VersionText => string.IsNullOrWhiteSpace(Version) ? "" : $"v{Version}";
    public bool HasBadge => BadgeCount > 0;
    public string BadgeText => BadgeCount > 99 ? "99+" : BadgeCount.ToString();

    partial void OnStatusChanged(PluginStatus value)
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsProblem));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanToggle));
        OnPropertyChanged(nameof(NeedsSetup));
    }

    partial void OnToolTextChanged(string value) => OnPropertyChanged(nameof(HasToolText));

    partial void OnIsEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(ToggleToolTip));
        OnPropertyChanged(nameof(CanToggle));
    }
    partial void OnVersionChanged(string value) => OnPropertyChanged(nameof(VersionText));
    partial void OnBadgeCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasBadge));
        OnPropertyChanged(nameof(BadgeText));
    }

    public void Apply(PluginInfo info)
    {
        Name = info.Name;
        Version = info.Version;
        Description = info.Description;
        IsEnabled = info.IsEnabled;
        Status = info.Status;
        Detail = info.Detail;
        HasCard = info.HasCard;
        ToolText = string.Join(Environment.NewLine, info.ToolLines);
        BadgeCount = info.BadgeCount;
    }
}

/// <summary>One input of a plugin's settings form (the value is edited as text; lines are separated by newlines).</summary>
public sealed partial class PluginConfigFieldViewModel : ObservableObject
{
    private readonly Func<string, string?> _lookup;

    public PluginConfigField Field { get; }
    public string Key => Field.Key;
    public string Label => Field.Label;
    public string Description => Field.Description;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Field.Description);
    public IReadOnlyList<string> Options => Field.Options;
    public bool IsSelect => Field.Type == PluginConfigFieldType.Select;
    public bool IsLines => Field.Type == PluginConfigFieldType.Lines;
    public bool IsPlainText => !IsSelect && !IsLines;
    public string LabelText => Field.Required ? $"{Field.Label} *" : Field.Label;

    [ObservableProperty] private string _value = "";
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private bool _isVisible = true;

    public bool HasError => !string.IsNullOrEmpty(Error);

    public PluginConfigFieldViewModel(PluginConfigField field, string value, Func<string, string?> lookup)
    {
        Field = field;
        _lookup = lookup;
        _value = value;
        RefreshVisibility();
    }

    partial void OnErrorChanged(string value) => OnPropertyChanged(nameof(HasError));

    public void RefreshVisibility()
        => IsVisible = Field.ShowWhenKey is null || string.Equals(_lookup(Field.ShowWhenKey), Field.ShowWhenValue, StringComparison.Ordinal);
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
    [ObservableProperty] private int _totalBadgeCount;
    [ObservableProperty] private bool _isNodeMissing;
    [ObservableProperty] private string _nodeStatusText = "";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private PluginItemViewModel? _selectedItem;
    [ObservableProperty] private string _selectedLogs = "";
    [ObservableProperty] private bool _hasConfig;
    [ObservableProperty] private bool _isSaving;
    [ObservableProperty] private string _configMessage = "";

    public ObservableCollection<PluginConfigFieldViewModel> ConfigFields { get; } = [];

    /// <summary>Raised when the user wants to see a plugin's card; the view opens the window (this class has no UI).</summary>
    public event Action<PluginCardInfo>? CardRequested;

    public string PluginsDirectory => _service.PluginsDirectory;
    public string SummaryText => RunningCount > 0 ? $"{RunningCount}" : "";
    public bool HasTotalBadge => TotalBadgeCount > 0;
    public string TotalBadgeText => TotalBadgeCount > 99 ? "99+" : TotalBadgeCount.ToString();

    public PluginSidebarViewModel(IPluginService service, IUiDispatcher dispatcher)
    {
        _service = service;
        _dispatcher = dispatcher;
        _service.Changed += OnServiceChanged;
        Rebuild();
    }

    partial void OnRunningCountChanged(int value) => OnPropertyChanged(nameof(SummaryText));
    partial void OnTotalBadgeCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasTotalBadge));
        OnPropertyChanged(nameof(TotalBadgeText));
    }
    partial void OnSelectedItemChanged(PluginItemViewModel? value)
    {
        RefreshLogs();
        LoadConfig();
    }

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

    [RelayCommand]
    private void OpenCard(PluginItemViewModel? item)
    {
        if (item is not null && _service.GetCard(item.Id) is { } card)
        {
            CardRequested?.Invoke(card);
        }
    }

    [RelayCommand]
    private async Task SaveConfigAsync()
    {
        var item = SelectedItem;
        if (item is null || IsSaving)
        {
            return;
        }

        IsSaving = true;
        ConfigMessage = string.Empty;
        foreach (var f in ConfigFields)
        {
            f.Error = string.Empty;
        }

        try
        {
            var values = ConfigFields.ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
            // Saving re-checks gh/glab login (starts a process), so keep it off the UI thread.
            var result = await Task.Run(() => _service.SaveConfig(item.Id, values)).ConfigureAwait(true);
            if (result.Succeeded)
            {
                LoadConfig();
                ConfigMessage = "저장했습니다."; // after the reload, which clears the message
                return;
            }

            foreach (var (key, message) in result.Errors)
            {
                var field = ConfigFields.FirstOrDefault(f => f.Key == key);
                if (field is not null)
                {
                    field.Error = message;
                }
                else
                {
                    ConfigMessage = message;
                }
            }

            if (string.IsNullOrEmpty(ConfigMessage))
            {
                ConfigMessage = "입력값을 확인해 주세요.";
            }
        }
        finally
        {
            IsSaving = false;
        }
    }

    private void LoadConfig()
    {
        ConfigFields.Clear();
        ConfigMessage = string.Empty;
        var item = SelectedItem;
        var view = item is null ? null : _service.GetConfig(item.Id);
        HasConfig = view is not null;
        if (view is null)
        {
            return;
        }

        foreach (var field in view.Fields)
        {
            var vm = new PluginConfigFieldViewModel(
                field,
                view.Values.TryGetValue(field.Key, out var v) ? v : string.Empty,
                key => ConfigFields.FirstOrDefault(x => x.Key == key)?.Value);
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PluginConfigFieldViewModel.Value))
                {
                    foreach (var other in ConfigFields)
                    {
                        other.RefreshVisibility();
                    }
                }
            };
            ConfigFields.Add(vm);
        }

        foreach (var f in ConfigFields)
        {
            f.RefreshVisibility();
        }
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
        TotalBadgeCount = Items.Sum(i => i.BadgeCount);

        var node = _service.Node;
        IsNodeMissing = !node.IsAvailable;
        NodeStatusText = node.IsAvailable
            ? $"{node.Message} 사용 중"
            : "Node.js가 설치되어 있지 않아 플러그인을 켤 수 없습니다. Node.js 22 이상을 설치한 뒤 새로고침해 주세요.";
    }

    public void Dispose() => _service.Changed -= OnServiceChanged;
}
