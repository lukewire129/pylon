using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Pylon.Core.Plugins.Notifications;
using Pylon.Core.Services;

namespace Pylon.Core.ViewModels.Features.Plugins;

public sealed partial class NotificationEntryViewModel : ObservableObject
{
    public string Id { get; }
    public string PluginId { get; }
    public string PluginName { get; }
    public PluginNotificationKind Kind { get; }
    public string KindLabel { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public string? ItemId { get; }
    public DateTimeOffset CreatedAt { get; }

    [ObservableProperty] private bool _isRead;

    public bool IsUnread => !IsRead;
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);
    public string TimeText => FormatRelativeTime(CreatedAt);

    partial void OnIsReadChanged(bool value) => OnPropertyChanged(nameof(IsUnread));

    public NotificationEntryViewModel(PluginNotification model)
    {
        Id = model.Id;
        PluginId = model.PluginId;
        PluginName = model.PluginName;
        Kind = model.Kind;
        KindLabel = model.KindLabel;
        Title = model.Title;
        Subtitle = model.Subtitle;
        ItemId = model.ItemId;
        CreatedAt = model.CreatedAt;
        _isRead = model.IsRead;
    }

    private static string FormatRelativeTime(DateTimeOffset createdAt)
    {
        var elapsed = DateTimeOffset.UtcNow - createdAt.ToUniversalTime();
        if (elapsed.TotalSeconds < 90)
        {
            return "방금";
        }

        if (elapsed.TotalMinutes < 60)
        {
            return $"{Math.Max(1, (int)Math.Round(elapsed.TotalMinutes))}분 전";
        }

        if (elapsed.TotalHours < 24)
        {
            return $"{Math.Max(1, (int)Math.Round(elapsed.TotalHours))}시간 전";
        }

        return $"{Math.Max(1, (int)Math.Round(elapsed.TotalDays))}일 전";
    }
}

/// <summary>ViewModel for the TitleBar notification bell and popup queue.</summary>
public sealed partial class NotificationQueueViewModel : ObservableObject, IDisposable
{
    private readonly IPluginNotificationService _service;
    private readonly IUiDispatcher _dispatcher;

    public ObservableCollection<NotificationEntryViewModel> Items { get; } = [];

    [ObservableProperty] private int _unreadCount;
    [ObservableProperty] private bool _hasItems;
    [ObservableProperty] private bool _isPopupOpen;

    public bool HasUnread => UnreadCount > 0;
    public bool IsEmpty => !HasItems;
    public string UnreadBadgeText => UnreadCount > 99 ? "99+" : UnreadCount.ToString();
    public string ToolTipText => HasUnread ? $"알림 ({UnreadCount}개 읽지 않음)" : "알림";

    partial void OnUnreadCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(UnreadBadgeText));
        OnPropertyChanged(nameof(ToolTipText));
    }

    partial void OnHasItemsChanged(bool value) => OnPropertyChanged(nameof(IsEmpty));

    public NotificationQueueViewModel(IPluginNotificationService service, IUiDispatcher dispatcher)
    {
        _service = service;
        _dispatcher = dispatcher;
        _service.Changed += OnServiceChanged;
        Rebuild();
    }

    [RelayCommand]
    private void TogglePopup() => IsPopupOpen = !IsPopupOpen;

    [RelayCommand]
    private void OpenNotification(NotificationEntryViewModel? entry)
    {
        if (entry is null)
        {
            return;
        }

        IsPopupOpen = false;
        _service.RequestNavigate(entry.PluginId, entry.ItemId, entry.Id);
    }

    [RelayCommand]
    private void DismissNotification(NotificationEntryViewModel? entry)
    {
        if (entry is not null)
        {
            _service.Dismiss(entry.Id);
        }
    }

    [RelayCommand]
    private void MarkAllRead() => _service.MarkAllRead();

    [RelayCommand]
    private void ClearAll() => _service.ClearAll();

    private void OnServiceChanged() => _dispatcher.Invoke(Rebuild);

    private void Rebuild()
    {
        var snapshot = _service.Notifications;
        Items.Clear();
        foreach (var item in snapshot)
        {
            Items.Add(new NotificationEntryViewModel(item));
        }

        HasItems = Items.Count > 0;
        UnreadCount = _service.UnreadCount;
    }

    public void Dispose() => _service.Changed -= OnServiceChanged;
}
