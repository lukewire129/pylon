using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Pylon.Core.Plugins;
using Pylon.Core.Plugins.Catalog;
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
    [ObservableProperty] private bool _isInstalled;
    [ObservableProperty] private bool _canUninstall;
    [ObservableProperty] private string? _imagePath;
    [ObservableProperty] private bool _hasUpdate;
    [ObservableProperty] private string? _sourceName;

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
    public bool HasImage => !string.IsNullOrEmpty(ImagePath);
    public bool HasNoImage => !HasImage;
    public string Initial => string.IsNullOrWhiteSpace(Name) ? "?" : Name.Trim()[..1].ToUpperInvariant();
    partial void OnImagePathChanged(string? value)
    {
        OnPropertyChanged(nameof(HasImage));
        OnPropertyChanged(nameof(HasNoImage));
    }

    partial void OnNameChanged(string value) => OnPropertyChanged(nameof(Initial));

    public bool HasSourceName => !string.IsNullOrWhiteSpace(SourceName);
    partial void OnSourceNameChanged(string? value) => OnPropertyChanged(nameof(HasSourceName));
    partial void OnHasUpdateChanged(bool value) => OnPropertyChanged(nameof(InstallStateText));

    public bool IsNotInstalled => !IsInstalled;
    public string InstallStateText => !IsInstalled ? "" : HasUpdate ? "업데이트" : IsEnabled ? "사용 중" : "설치됨";
    partial void OnIsInstalledChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNotInstalled));
        OnPropertyChanged(nameof(InstallStateText));
    }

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
        OnPropertyChanged(nameof(InstallStateText));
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
        IsInstalled = info.IsInstalled;
        CanUninstall = info.CanUninstall;
        ImagePath = info.ImagePath;
        HasUpdate = info.HasUpdate;
        SourceName = info.SourceName;
    }
}

/// <summary>One checkbox row of a settings field's "목록에서 고르기" list.</summary>
public sealed partial class PluginPickOptionViewModel : ObservableObject
{
    public string Value { get; }
    public string Label { get; }
    public string Group { get; }

    [ObservableProperty] private bool _isChecked;
    [ObservableProperty] private bool _isVisible = true;

    public PluginPickOptionViewModel(PluginPickOption option, bool isChecked)
    {
        Value = option.Value;
        Label = option.Label;
        Group = option.Group;
        _isChecked = isChecked;
    }
}

/// <summary>One sub-item of a list field (e.g. one server of a plugin that watches several), with its own set of fields.</summary>
public sealed partial class PluginConfigItemViewModel : ObservableObject
{
    private readonly PluginConfigField _list;

    public ObservableCollection<PluginConfigFieldViewModel> Fields { get; } = [];

    [ObservableProperty] private string _title = "";

    public PluginConfigItemViewModel(
        PluginConfigField list,
        IReadOnlyDictionary<string, string> initial,
        Action<PluginConfigItemViewModel> remove,
        Func<IReadOnlyDictionary<string, string>, Task<PluginDiscoverResult>>? discover)
    {
        _list = list;
        _remove = remove;
        foreach (var sub in list.ItemFields ?? [])
        {
            var vm = new PluginConfigFieldViewModel(
                sub,
                initial.TryGetValue(sub.Key, out var v) ? v : sub.Default ?? string.Empty,
                Values,
                discover);
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PluginConfigFieldViewModel.Value))
                {
                    foreach (var other in Fields)
                    {
                        other.RefreshVisibility();
                    }

                    UpdateTitle();
                }
            };
            Fields.Add(vm);
        }

        foreach (var f in Fields)
        {
            f.RefreshVisibility();
        }

        UpdateTitle();
    }

    private readonly Action<PluginConfigItemViewModel> _remove;

    [RelayCommand]
    private void Remove() => _remove(this);

    /// <summary>The item's current field values (what a discover script or a save sees).</summary>
    public IReadOnlyDictionary<string, string> Values()
        => Fields.ToDictionary(f => f.Key, f => f.GetValue(), StringComparer.Ordinal);

    private void UpdateTitle()
    {
        var template = string.IsNullOrWhiteSpace(_list.ItemTitle) ? "{" + (_list.ItemFields?.FirstOrDefault()?.Key ?? "") + "}" : _list.ItemTitle;
        var title = template;
        foreach (var f in Fields)
        {
            title = title.Replace("{" + f.Key + "}", f.Value.Trim());
        }

        title = string.Join(' ', title.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Title = title.Length == 0 ? _list.Label : title;
    }
}

/// <summary>One input of a plugin's settings form (the value is edited as text; lines are separated by newlines).</summary>
public sealed partial class PluginConfigFieldViewModel : ObservableObject
{
    private readonly Func<IReadOnlyDictionary<string, string>> _scope;
    private readonly Func<IReadOnlyDictionary<string, string>, Task<PluginDiscoverResult>>? _discover;

    public PluginConfigField Field { get; }
    public string Key => Field.Key;
    public string Label => Field.Label;
    public string Description => Field.Description;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Field.Description);
    public IReadOnlyList<string> Options => Field.Options;
    public bool IsSelect => Field.Type == PluginConfigFieldType.Select;
    public bool IsBoolean => Field.Type == PluginConfigFieldType.Boolean;
    public bool IsLines => Field.Type == PluginConfigFieldType.Lines;
    public bool IsList => Field.Type == PluginConfigFieldType.List;
    public bool IsPlainText => !IsSelect && !IsBoolean && !IsLines && !IsList;
    public bool ShowTopLabel => !IsBoolean;
    public string AddLabel => string.IsNullOrWhiteSpace(Field.AddLabel) ? "추가" : Field.AddLabel;

    /// <summary>List field: the sub-items (each with its own fields). Empty for every other type.</summary>
    public ObservableCollection<PluginConfigItemViewModel> ListItems { get; } = [];
    public string LabelText => Field.Required ? $"{Field.Label} *" : Field.Label;

    [ObservableProperty] private string _value = "";
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private bool _isVisible = true;

    public bool BoolValue
    {
        get => string.Equals(Value, "true", StringComparison.OrdinalIgnoreCase);
        set
        {
            var next = value ? "true" : "false";
            if (!string.Equals(Value, next, StringComparison.OrdinalIgnoreCase))
            {
                Value = next;
            }
        }
    }

    partial void OnValueChanged(string value) => OnPropertyChanged(nameof(BoolValue));

    public bool HasError => !string.IsNullOrEmpty(Error);

    /// <param name="scope">The current values of the form this field belongs to (the whole form, or one list item).</param>
    /// <param name="discover">Asks the plugin for the choices of "목록에서 고르기", given that scope's values.</param>
    public PluginConfigFieldViewModel(
        PluginConfigField field,
        string value,
        Func<IReadOnlyDictionary<string, string>> scope,
        Func<IReadOnlyDictionary<string, string>, Task<PluginDiscoverResult>>? discover = null)
    {
        Field = field;
        _scope = scope;
        _discover = discover;
        _value = value;
        if (IsList)
        {
            foreach (var item in PluginConfig.ParseItems(value))
            {
                ListItems.Add(NewItem(item));
            }
        }

        RefreshVisibility();
    }

    private PluginConfigItemViewModel NewItem(IReadOnlyDictionary<string, string> values)
        => new(Field, values, RemoveItem, _discover);

    private void RemoveItem(PluginConfigItemViewModel item) => ListItems.Remove(item);

    [RelayCommand]
    private void AddItem() => ListItems.Add(NewItem(new Dictionary<string, string>()));

    /// <summary>What goes into the form's values: the text, or for a list the JSON of its items.</summary>
    public string GetValue()
        => IsList ? PluginConfig.FormatItems(Field, ListItems.Select(i => i.Values())) : Value;

    public void ClearErrors()
    {
        Error = string.Empty;
        foreach (var item in ListItems)
        {
            foreach (var f in item.Fields)
            {
                f.ClearErrors();
            }
        }
    }

    // ---- "목록에서 고르기": the plugin's discover script offers choices; applying them rewrites this field's lines ----

    public bool HasPicker => Field.Picker && _discover is not null;
    public ObservableCollection<PluginPickOptionViewModel> PickOptions { get; } = [];

    [ObservableProperty] private bool _isPickerOpen;
    [ObservableProperty] private bool _isPickerLoading;
    [ObservableProperty] private string _pickerMessage = "";
    [ObservableProperty] private string _pickerFilter = "";

    public string PickerSummary => PickOptions.Count == 0 ? "" : $"{PickOptions.Count(o => o.IsChecked)} / {PickOptions.Count}개 선택";

    partial void OnPickerFilterChanged(string value)
    {
        var q = value.Trim();
        foreach (var o in PickOptions)
        {
            o.IsVisible = q.Length == 0
                || o.Label.Contains(q, StringComparison.OrdinalIgnoreCase)
                || o.Group.Contains(q, StringComparison.OrdinalIgnoreCase);
        }
    }

    [RelayCommand]
    private async Task OpenPickerAsync()
    {
        if (_discover is null || IsPickerLoading)
        {
            return;
        }

        IsPickerOpen = true;
        IsPickerLoading = true;
        PickerMessage = "목록을 가져오는 중…";
        try
        {
            var result = await _discover(_scope()).ConfigureAwait(true);
            foreach (var o in PickOptions)
            {
                o.PropertyChanged -= OnPickOptionChanged;
            }

            PickOptions.Clear();
            PickerFilter = string.Empty;
            if (!result.Succeeded)
            {
                PickerMessage = result.Message;
                return;
            }

            var current = SplitLines(Value).ToHashSet(StringComparer.Ordinal);
            foreach (var option in result.Options)
            {
                var vm = new PluginPickOptionViewModel(option, current.Contains(option.Value));
                vm.PropertyChanged += OnPickOptionChanged;
                PickOptions.Add(vm);
            }

            PickerMessage = result.Options.Count == 0
                ? (string.IsNullOrWhiteSpace(result.Message) ? "가져올 수 있는 항목이 없습니다." : result.Message)
                : result.Message;
            OnPropertyChanged(nameof(PickerSummary));
        }
        finally
        {
            IsPickerLoading = false;
        }
    }

    private void OnPickOptionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PluginPickOptionViewModel.IsChecked))
        {
            OnPropertyChanged(nameof(PickerSummary));
        }
    }

    /// <summary>Checks what the search currently shows.</summary>
    [RelayCommand]
    private void SelectAllPicked() => SetVisiblePicked(true);

    /// <summary>Unchecks what the search currently shows.</summary>
    [RelayCommand]
    private void ClearAllPicked() => SetVisiblePicked(false);

    private void SetVisiblePicked(bool isChecked)
    {
        foreach (var o in PickOptions.Where(o => o.IsVisible))
        {
            o.IsChecked = isChecked;
        }
    }

    /// <summary>
    /// Rewrites the lines: entries the list does not know (typed by hand, other servers) stay, unchecked ones from the list go,
    /// checked ones are added at the end.
    /// </summary>
    [RelayCommand]
    private void ApplyPicker()
    {
        Value = MergePicked(Value, PickOptions.Select(o => (o.Value, o.IsChecked)).ToList());
        IsPickerOpen = false;
    }

    [RelayCommand]
    private void ClosePicker() => IsPickerOpen = false;

    public static string MergePicked(string currentValue, IReadOnlyList<(string Value, bool IsChecked)> options)
    {
        var known = options.ToDictionary(o => o.Value, o => o.IsChecked, StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var line in SplitLines(currentValue))
        {
            if ((!known.TryGetValue(line, out var keep) || keep) && !result.Contains(line, StringComparer.Ordinal))
            {
                result.Add(line);
            }
        }

        foreach (var (value, isChecked) in options)
        {
            if (isChecked && !result.Contains(value, StringComparer.Ordinal))
            {
                result.Add(value);
            }
        }

        return string.Join(Environment.NewLine, result);
    }

    private static IEnumerable<string> SplitLines(string text)
        => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    partial void OnErrorChanged(string value) => OnPropertyChanged(nameof(HasError));

    public void RefreshVisibility()
        => IsVisible = Field.ShowWhenKey is null
            || (_scope().TryGetValue(Field.ShowWhenKey, out var current) && string.Equals(current, Field.ShowWhenValue, StringComparison.Ordinal));
}

/// <summary>Install or update confirmation shown before catalog files are downloaded.</summary>
public sealed record PluginInstallPrompt(string Title, string Message);

/// <summary>
/// View model of the sidebar "플러그인" section and of the plugin manager window.
/// It only talks to <see cref="IPluginService"/>; nothing else in the app depends on it.
/// </summary>
public sealed partial class PluginSidebarViewModel : ObservableObject, IDisposable
{
    private readonly IPluginService _service;
    private readonly IUiDispatcher _dispatcher;

    /// <summary>Installed plugins only (the sidebar section).</summary>
    public ObservableCollection<PluginItemViewModel> Items { get; } = [];

    /// <summary>Everything that can be installed or is installed (the plugin window's list).</summary>
    public ObservableCollection<PluginItemViewModel> Catalog { get; } = [];

    [ObservableProperty] private bool _isExpanded;
    /// <summary>The full-size plugin catalog replaces the workspace area while this is on.</summary>
    [ObservableProperty] private bool _isCatalogOpen;
    [ObservableProperty] private bool _hasPlugins;
    [ObservableProperty] private bool _hasCatalog;
    [ObservableProperty] private bool _isInstalling;
    [ObservableProperty] private bool _isRefreshingCatalog;
    [ObservableProperty] private string _catalogStatus = "";
    [ObservableProperty] private string _newSourceUrl = "";
    [ObservableProperty] private string _sourceMessage = "";

    /// <summary>Where plugins come from (the built-in repository and the ones the user added).</summary>
    public ObservableCollection<PluginSourceInfo> Sources { get; } = [];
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

    /// <summary>Raised when the settings popup should open for the selected plugin (after install, or on [설정]).</summary>
    public event Action<PluginItemViewModel>? SettingsRequested;

    /// <summary>
    /// Asked before a catalog plugin is installed or updated. Null means the host has no UI
    /// (tests); the desktop app always sets this and defaults the dialog to No.
    /// </summary>
    public Func<PluginInstallPrompt, bool>? ConfirmInstall;

    private string? _configKey;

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
    private async Task OpenCatalogAsync()
    {
        IsCatalogOpen = true;
        // The list comes from the cache at once; reread the sources when it is old or was never read.
        var last = _service.CatalogRefreshed;
        if (last is null || DateTimeOffset.UtcNow - last > TimeSpan.FromMinutes(30))
        {
            await RefreshCatalogCoreAsync().ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private void OpenSettings(PluginItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        SelectedItem = item;
        EnsureConfigLoaded();
        if (HasConfig)
        {
            SettingsRequested?.Invoke(item);
        }
    }

    [RelayCommand]
    private void CloseCatalog() => IsCatalogOpen = false;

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

    [RelayCommand]
    private async Task InstallAsync(PluginItemViewModel? item)
    {
        if (item is null || IsInstalling)
        {
            return;
        }

        if (!ConfirmCatalogChange(item, update: false))
        {
            return;
        }

        IsInstalling = true;
        Message = string.Empty;
        try
        {
            var id = item.Id;
            var result = await Task.Run(() => _service.Install(id)).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                Message = $"'{item.Name}'을(를) 설치하지 못했습니다. {result.Message}";
            }
            else if (item.IsInstalled)
            {
                // Installed: if it cannot start without settings, the settings page is the next step.
                SelectedItem = item;
                EnsureConfigLoaded();
                if (HasConfig && item.NeedsSetup)
                {
                    SettingsRequested?.Invoke(item);
                }
            }
        }
        finally
        {
            IsInstalling = false;
        }
    }

    [RelayCommand]
    private async Task UpdateAsync(PluginItemViewModel? item)
    {
        if (item is null || IsInstalling)
        {
            return;
        }

        if (!ConfirmCatalogChange(item, update: true))
        {
            return;
        }

        IsInstalling = true;
        Message = string.Empty;
        try
        {
            var id = item.Id;
            var result = await Task.Run(() => _service.Update(id)).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                Message = $"'{item.Name}'을(를) 업데이트하지 못했습니다. {result.Message}";
            }
        }
        finally
        {
            IsInstalling = false;
        }
    }

    [RelayCommand]
    private async Task UninstallAsync(PluginItemViewModel? item)
    {
        if (item is null || IsInstalling)
        {
            return;
        }

        IsInstalling = true;
        Message = string.Empty;
        try
        {
            var id = item.Id;
            var result = await Task.Run(() => _service.Uninstall(id)).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                Message = $"'{item.Name}'을(를) 제거하지 못했습니다. {result.Message}";
            }
        }
        finally
        {
            IsInstalling = false;
        }
    }

    private bool ConfirmCatalogChange(PluginItemViewModel item, bool update)
    {
        if (ConfirmInstall is null)
        {
            return true;
        }

        var source = string.IsNullOrWhiteSpace(item.SourceName) ? "알 수 없는 저장소" : item.SourceName;
        var action = update ? "업데이트" : "설치";
        var prompt = new PluginInstallPrompt(
            $"플러그인 {action}",
            $"'{item.Name}' 플러그인을 {action}합니다.\n\n" +
            $"출처: {source}\n" +
            "이 플러그인은 현재 사용자 권한으로 이 PC에서 코드를 실행할 수 있습니다. " +
            "파일 읽기·쓰기, 명령 실행, 네트워크 접근이 가능합니다.\n\n" +
            $"{action}할까요?");
        return ConfirmInstall(prompt);
    }

    [RelayCommand]
    private Task RefreshCatalogAsync() => RefreshCatalogCoreAsync();

    private async Task RefreshCatalogCoreAsync()
    {
        if (IsRefreshingCatalog)
        {
            return;
        }

        IsRefreshingCatalog = true;
        CatalogStatus = "플러그인 목록을 가져오는 중…";
        try
        {
            // gh / glab calls: off the UI thread.
            await Task.Run(() => { _service.RefreshCatalog(); _service.Refresh(); }).ConfigureAwait(true);
        }
        finally
        {
            IsRefreshingCatalog = false;
            UpdateCatalogStatus();
        }
    }

    [RelayCommand]
    private void AddSource()
    {
        SourceMessage = string.Empty;
        var result = _service.AddSource(NewSourceUrl);
        if (!result.Succeeded)
        {
            SourceMessage = result.Message;
            return;
        }

        NewSourceUrl = string.Empty;
        _ = RefreshCatalogCoreAsync();
    }

    [RelayCommand]
    private void RemoveSource(PluginSourceInfo? source)
    {
        if (source is not null && !source.IsBuiltin)
        {
            _service.RemoveSource(source.Id);
        }
    }

    private void UpdateCatalogStatus()
    {
        var sources = _service.Sources;
        var failed = sources.FirstOrDefault(x => x.Error.Length > 0);
        var last = _service.CatalogRefreshed;
        CatalogStatus = failed is not null
            ? $"{failed.Display}: {failed.Error}"
            : last is null ? "" : $"마지막 갱신 {last.Value.ToLocalTime():HH:mm} · 소스 {sources.Count}개";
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
            f.ClearErrors();
        }

        try
        {
            var values = ConfigFields.ToDictionary(f => f.Key, f => f.GetValue(), StringComparer.Ordinal);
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
                var field = FindFieldForError(key);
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

    /// <summary>"key" is a top-level field; "listKey.index.fieldKey" a field inside a list item.</summary>
    private PluginConfigFieldViewModel? FindFieldForError(string key)
    {
        var parts = key.Split('.');
        var top = ConfigFields.FirstOrDefault(f => f.Key == parts[0]);
        if (parts.Length != 3 || top is null || !int.TryParse(parts[1], out var index) || index < 0 || index >= top.ListItems.Count)
        {
            return parts.Length == 1 ? top : null;
        }

        return top.ListItems[index].Fields.FirstOrDefault(f => f.Key == parts[2]);
    }

    /// <summary>Loads the settings form when the selection or its installed state changed; keeps unsaved edits otherwise.</summary>
    private void EnsureConfigLoaded()
    {
        var key = SelectedItem is null ? null : $"{SelectedItem.Id}|{SelectedItem.IsInstalled}";
        if (key != _configKey)
        {
            LoadConfig();
        }
    }

    private void LoadConfig()
    {
        _configKey = SelectedItem is null ? null : $"{SelectedItem.Id}|{SelectedItem.IsInstalled}";
        ConfigFields.Clear();
        ConfigMessage = string.Empty;
        var item = SelectedItem;
        var view = item is null ? null : _service.GetConfig(item.Id);
        // Fields the plugin's own card manages (e.g. the servers of repo-watch) are not part of this form.
        var shown = view?.Fields.Where(f => !f.Hidden).ToList() ?? [];
        HasConfig = shown.Count > 0;
        if (view is null || shown.Count == 0)
        {
            return;
        }

        foreach (var field in shown)
        {
            var pluginId = item!.Id;
            var vm = new PluginConfigFieldViewModel(
                field,
                view.Values.TryGetValue(field.Key, out var v) ? v : string.Empty,
                () => ConfigFields.ToDictionary(x => x.Key, x => x.GetValue(), StringComparer.Ordinal),
                // Uses the values as typed, not as saved, so a list follows the form (e.g. the server just switched to GitLab).
                async values => await Task.Run(() => _service.Discover(pluginId, values)).ConfigureAwait(true));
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

        foreach (var stale in Catalog.Where(i => infos.All(p => p.Id != i.Id)).ToList())
        {
            Catalog.Remove(stale);
        }

        for (var index = 0; index < infos.Count; index++)
        {
            var info = infos[index];
            var existing = Catalog.FirstOrDefault(i => i.Id == info.Id);
            if (existing is null)
            {
                existing = new PluginItemViewModel(info.Id);
                Catalog.Insert(Math.Min(index, Catalog.Count), existing);
            }
            else
            {
                var currentIndex = Catalog.IndexOf(existing);
                if (currentIndex != index && index < Catalog.Count)
                {
                    Catalog.Move(currentIndex, index);
                }
            }

            existing.Apply(info);
        }

        var installed = Catalog.Where(i => i.IsInstalled).ToList();
        foreach (var stale in Items.Where(i => !installed.Contains(i)).ToList())
        {
            Items.Remove(stale);
        }

        for (var index = 0; index < installed.Count; index++)
        {
            if (!Items.Contains(installed[index]))
            {
                Items.Insert(Math.Min(index, Items.Count), installed[index]);
            }
            else
            {
                var currentIndex = Items.IndexOf(installed[index]);
                if (currentIndex != index && index < Items.Count)
                {
                    Items.Move(currentIndex, index);
                }
            }
        }

        if (SelectedItem is not null && !Catalog.Contains(SelectedItem))
        {
            SelectedItem = null;
        }

        Sources.Clear();
        foreach (var source in _service.Sources)
        {
            Sources.Add(source);
        }

        if (!IsRefreshingCatalog)
        {
            UpdateCatalogStatus();
        }

        EnsureConfigLoaded();
        HasPlugins = Items.Count > 0;
        HasCatalog = Catalog.Count > 0;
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
