using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Pylon.Core.Automation;
using Pylon.Core.Domain;
using Pylon.Core.Services;

namespace Pylon.Core.ViewModels.Features.Workspace;

/// <summary>
/// Workspace card displaying a bot automation's execution history in 4-week (28-day) slices.
/// Clicking a day shows its runs; clicking a run opens its markdown output log.
/// </summary>
public sealed partial class AutomationHistoryTabViewModel : WorkspaceTabViewModel
{
    private readonly BotAutomationService _automations;
    private readonly IUiDispatcher _dispatcher;
    private readonly Func<DateOnly> _todayProvider;
    private readonly Action<ProjectModel, AutomationInfo?>? _openEditor;
    private readonly Action<string>? _openLogFile;
    private readonly Action<string>? _openFolder;
    private readonly Action<ProjectModel, string>? _onMigrated;
    private bool _disposed;

    public ProjectModel Bot { get; private set; }
    public string AutomationName { get; }

    public ObservableCollection<AutomationHistoryDayCell> Days { get; } = [];
    public ObservableCollection<AutomationRunHistoryEntry> SelectedDayRuns { get; } = [];

    [ObservableProperty]
    private AutomationInfo? _info;

    [ObservableProperty]
    private string _scheduleText = string.Empty;

    [ObservableProperty]
    private string _placeText = string.Empty;

    [ObservableProperty]
    private string _permissionText = string.Empty;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private string _statusDotKey = "off";

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private bool _isApproved;

    [ObservableProperty]
    private bool _canRunNow;

    [ObservableProperty]
    private bool _isDeferred;

    [ObservableProperty]
    private bool _canDefer;

    [ObservableProperty]
    private bool _canMigrate;

    [ObservableProperty]
    private string _deferButtonText = "미루기…";

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private int _pageOffset;

    [ObservableProperty]
    private string _rangeLabel = string.Empty;

    [ObservableProperty]
    private bool _canGoNext;

    [ObservableProperty]
    private string _summaryText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedDay))]
    private AutomationHistoryDayCell? _selectedDay;

    [ObservableProperty]
    private string _selectedDayTitle = string.Empty;

    [ObservableProperty]
    private bool _hasSelectedDayRuns;

    public bool HasSelectedDay => SelectedDay is not null;

    public const string AreaScopePrefix = "automation:";

    public static string KeyFor(string botFolder, string automationName) =>
        $"automation-history:{WorkspacePath.Normalize(botFolder).ToLowerInvariant()}|{automationName.ToLowerInvariant()}";

    public static string AreaScopeFor(string automationName) =>
        $"{AreaScopePrefix}{automationName.Trim().ToLowerInvariant()}";

    public static bool IsAutomationAreaScope(string? areaScope) =>
        !string.IsNullOrWhiteSpace(areaScope) &&
        areaScope.StartsWith(AreaScopePrefix, StringComparison.OrdinalIgnoreCase);

    public AutomationHistoryTabViewModel(
        ProjectModel bot,
        string automationName,
        BotAutomationService automations,
        IUiDispatcher dispatcher,
        Action<ProjectModel, AutomationInfo?>? openEditor = null,
        Action<string>? openLogFile = null,
        Action<string>? openFolder = null,
        Func<DateOnly>? todayProvider = null,
        Action<ProjectModel, string>? onMigrated = null)
        : base(
            KeyFor(bot.RootPath, automationName),
            WorkspaceTabKind.AutomationHistory,
            $"자동화 · {automationName}",
            $"{bot.Name} · 4주 실행 이력")
    {
        Bot = bot;
        AutomationName = automationName;
        _automations = automations;
        _dispatcher = dispatcher;
        _openEditor = openEditor;
        _openLogFile = openLogFile;
        _openFolder = openFolder;
        _todayProvider = todayProvider ?? (() => DateOnly.FromDateTime(DateTime.Now));
        _onMigrated = onMigrated;

        _automations.Changed += OnAutomationsChanged;
        Refresh();
    }

    private void OnAutomationsChanged()
    {
        if (_disposed)
        {
            return;
        }

        _dispatcher.Invoke(() =>
        {
            if (!_disposed)
            {
                Refresh();
            }
        });
    }

    public void UpdateBot(ProjectModel updatedBot)
    {
        if (updatedBot is null)
        {
            return;
        }

        Bot = updatedBot;
        Subtitle = $"{updatedBot.Name} · 4주 실행 이력";
        OnPropertyChanged(nameof(Bot));
    }

    public override void OnClosed()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _automations.Changed -= OnAutomationsChanged;
        base.OnClosed();
    }

    [RelayCommand]
    public void Refresh()
    {
        var current = _automations.Get(Bot.RootPath, AutomationName);
        Info = current;

        if (current is null)
        {
            ScheduleText = "삭제됨";
            PlaceText = string.Empty;
            PermissionText = string.Empty;
            StatusText = "자동화 파일이 삭제되었거나 이름이 바뀌었습니다.";
            StatusDotKey = "off";
            IsRunning = false;
            IsApproved = false;
            CanRunNow = false;
            IsDeferred = false;
            CanDefer = false;
            CanMigrate = false;
            DeferButtonText = "미루기…";
            ErrorMessage = StatusText;
        }
        else if (!current.Definition.IsValid)
        {
            ScheduleText = "오류";
            PlaceText = string.Empty;
            PermissionText = string.Empty;
            StatusText = current.StatusText;
            StatusDotKey = "failed";
            IsRunning = false;
            IsApproved = false;
            CanRunNow = false;
            IsDeferred = false;
            CanDefer = false;
            CanMigrate = true;
            DeferButtonText = "미루기…";
            ErrorMessage = current.Definition.Error;
        }
        else
        {
            ScheduleText = current.Definition.Schedule.Describe();
            PlaceText = current.Definition.PlaceText;
            PermissionText = current.Definition.PermissionText;
            StatusText = current.StatusText;
            IsRunning = current.IsRunning;
            IsApproved = current.IsApproved;
            CanRunNow = !current.IsRunning;
            IsDeferred = current.IsDeferred;
            CanDefer = current.IsApproved && !current.IsRunning && current.Definition.Schedule.Kind != AutomationScheduleKind.Manual;
            CanMigrate = !current.IsRunning;
            DeferButtonText = current.IsDeferred ? "미뤄짐…" : "미루기…";
            ErrorMessage = null;
            StatusDotKey = current.IsRunning ? "running"
                : !current.IsApproved ? "off"
                : current.LastResult is { } r &&
                  (r.Contains("실패", StringComparison.Ordinal) ||
                   r.Contains("시작하지 못함", StringComparison.Ordinal) ||
                   r.Contains("시간 초과", StringComparison.Ordinal))
                    ? "failed"
                    : "on";
        }

        var entries = _automations.ReadHistory(Bot.RootPath, AutomationName);
        var today = _todayProvider();
        var page = AutomationHistoryStore.BuildFourWeekPage(entries, today, PageOffset);

        PageOffset = page.PageOffset;
        RangeLabel = page.RangeLabel;
        CanGoNext = page.CanGoNext;
        SummaryText = page.TotalRuns == 0
            ? "이 4주 동안 실행 이력이 없습니다."
            : $"실행일 {page.ActiveDaysCount}/28일 · 총 {page.TotalRuns}회 (성공 {page.SucceededCount} · 실패 {page.FailedCount})";

        var previousSelectedDate = SelectedDay?.Date;
        Days.Clear();
        foreach (var cell in page.Days)
        {
            Days.Add(cell);
        }

        var nextSelected = previousSelectedDate is { } prev
            ? Days.FirstOrDefault(d => d.Date == prev)
            : null;
        nextSelected ??= Days.LastOrDefault(d => d.HasRuns)
            ?? Days.FirstOrDefault(d => d.IsToday)
            ?? Days.LastOrDefault();

        SelectDay(nextSelected);
    }

    [RelayCommand]
    private void PreviousFourWeeks()
    {
        PageOffset -= 1;
        SelectedDay = null;
        Refresh();
    }

    [RelayCommand]
    private void NextFourWeeks()
    {
        if (PageOffset >= 0)
        {
            return;
        }

        PageOffset += 1;
        SelectedDay = null;
        Refresh();
    }

    [RelayCommand]
    private void JumpToCurrent()
    {
        if (PageOffset == 0)
        {
            return;
        }

        PageOffset = 0;
        SelectedDay = null;
        Refresh();
    }

    [RelayCommand]
    private void SelectDay(AutomationHistoryDayCell? cell)
    {
        SelectedDay = cell;
        SelectedDayRuns.Clear();

        if (cell is null)
        {
            SelectedDayTitle = string.Empty;
            HasSelectedDayRuns = false;
            return;
        }

        SelectedDayTitle = cell.HasRuns
            ? $"{cell.DateText} · {cell.RunCount}회 실행"
            : $"{cell.DateText} · 실행 없음";
        foreach (var run in cell.Runs)
        {
            SelectedDayRuns.Add(run);
        }

        HasSelectedDayRuns = SelectedDayRuns.Count > 0;
    }

    [RelayCommand]
    private void OpenRunLog(AutomationRunHistoryEntry? entry)
    {
        if (entry is { HasRunFile: true, RunFilePath: { } path })
        {
            _openLogFile?.Invoke(path);
        }
    }

    [RelayCommand]
    private void RunNow()
    {
        if (!CanRunNow)
        {
            return;
        }

        _ = Task.Run(() => _automations.RunNowAsync(Bot, AutomationName));
    }

    [RelayCommand]
    private void EditAutomation()
    {
        _openEditor?.Invoke(Bot, Info);
    }

    [RelayCommand]
    private void OpenRunsFolder()
    {
        var folder = AutomationHistoryStore.RunsFolder(Bot.RootPath, AutomationName);
        _openFolder?.Invoke(folder);
    }

    public IReadOnlyList<ProjectModel> GetMigrationTargets() => _automations.OtherBots(Bot);

    public DateTimeOffset? DeferToday() => Info is { Definition.IsValid: true } info ? _automations.DeferToday(info.Definition) : null;
    public DateTimeOffset? DeferDays(int days) => Info is { Definition.IsValid: true } info ? _automations.DeferDays(info.Definition, days) : null;
    public DateTimeOffset? SkipNext() => Info is { Definition.IsValid: true } info ? _automations.SkipNext(info.Definition) : null;
    public DateTimeOffset? Snooze(TimeSpan duration) => Info is { Definition.IsValid: true } info ? _automations.Snooze(info.Definition, duration) : null;
    public DateTimeOffset? PreviewPullEarlier() => Info is { Definition.IsValid: true } info ? _automations.PreviewPullEarlier(info.Definition) : null;
    public DateTimeOffset? PullEarlier() => Info is { Definition.IsValid: true } info ? _automations.PullEarlier(info.Definition) : null;

    public void ClearDeferral()
    {
        if (Info is { Definition.IsValid: true } info)
        {
            _automations.ClearDeferral(info.Definition);
        }
    }

    public string? MigrateTo(ProjectModel targetBot)
    {
        if (Info is not { } info)
        {
            return "이관할 자동화를 찾을 수 없습니다.";
        }

        var (moved, error) = _automations.Move(Bot, info.Definition, targetBot);
        if (error is not null || moved is null)
        {
            return error ?? "자동화를 이관하지 못했습니다.";
        }

        _onMigrated?.Invoke(targetBot, moved.Name);
        return null;
    }
}
