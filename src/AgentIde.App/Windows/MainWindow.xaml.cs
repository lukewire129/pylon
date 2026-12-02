using System.ComponentModel;
using System.Windows;
using AgentIde.Core.ViewModels.Features.Notifications;
using AgentIde.Core.ViewModels.Features.Sidebar;
using AgentIde.Core.ViewModels.Shell;
using Wpf.Ui.Controls;

namespace AgentIde.App.Windows;

public partial class MainWindow : FluentWindow
{
    private readonly MainShellViewModel _viewModel;
    private ApprovalToastWindow? _approvalToastWindow;
    private bool _isModalDialogActive;

    public MainWindow(MainShellViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        Loaded += OnLoaded;
        LocationChanged += OnWindowBoundsChanged;
        SizeChanged += OnWindowBoundsChanged;
        StateChanged += OnWindowStateChanged;

        _viewModel.Sidebar.PropertyChanged += OnSidebarPropertyChanged;
        _viewModel.Notifications.PropertyChanged += OnNotificationsPropertyChanged;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        await _viewModel.InitializeAsync();
        SyncApprovalToastWindow();
    }

    private void OnSidebarPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LeftSidebarViewModel.IsAddBotDialogOpen) && _viewModel.Sidebar.IsAddBotDialogOpen)
        {
            ShowOwnedModal(() => new AddBotDialogWindow(this, _viewModel.Sidebar));
            return;
        }

        if (e.PropertyName == nameof(LeftSidebarViewModel.IsAddGroupDialogOpen) && _viewModel.Sidebar.IsAddGroupDialogOpen)
        {
            ShowOwnedModal(() => new AddProjectGroupDialogWindow(this, _viewModel.Sidebar));
            return;
        }

        if (e.PropertyName == nameof(LeftSidebarViewModel.IsAddProjectDialogOpen) && _viewModel.Sidebar.IsAddProjectDialogOpen)
        {
            ShowOwnedModal(() => new AddProjectDialogWindow(this, _viewModel.Sidebar));
            return;
        }

        if (e.PropertyName == nameof(LeftSidebarViewModel.IsAddWorktreeDialogOpen) && _viewModel.Sidebar.IsAddWorktreeDialogOpen)
        {
            ShowOwnedModal(() => new AddWorktreeDialogWindow(this, _viewModel.Sidebar));
        }
    }

    private void OnNotificationsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(BotNotificationsViewModel.IsToastVisible) or nameof(BotNotificationsViewModel.ActiveToast))
        {
            Dispatcher.Invoke(SyncApprovalToastWindow);
        }
    }

    private void OnWindowBoundsChanged(object? sender, EventArgs e)
    {
        SyncPopupAndToastPositions();
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        SyncApprovalToastWindow();
        SyncPopupAndToastPositions();
    }

    private void ShowOwnedModal(Func<Window> dialogFactory)
    {
        if (_isModalDialogActive || !IsLoaded)
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (_isModalDialogActive || !IsLoaded)
            {
                return;
            }

            _isModalDialogActive = true;
            try
            {
                var dialog = dialogFactory();
                dialog.ShowDialog();
            }
            finally
            {
                _isModalDialogActive = false;
            }
        });
    }

    private void SyncApprovalToastWindow()
    {
        if (!IsLoaded)
        {
            return;
        }

        var shouldShow = _viewModel.Notifications.IsToastVisible &&
                         _viewModel.Notifications.ActiveToast is not null &&
                         WindowState != WindowState.Minimized;

        if (!shouldShow)
        {
            _approvalToastWindow?.Hide();
            return;
        }

        _approvalToastWindow ??= new ApprovalToastWindow(this, _viewModel.Notifications);
        if (!_approvalToastWindow.IsVisible)
        {
            _approvalToastWindow.Show();
        }

        _approvalToastWindow.Reposition();
    }

    private void SyncPopupAndToastPositions()
    {
        _approvalToastWindow?.Reposition();

        // Nudge WPF Popup offset to keep independent HWND locked to NotificationBellButton on window move/resize.
        if (NotificationBellPopup.IsOpen)
        {
            var original = NotificationBellPopup.HorizontalOffset;
            NotificationBellPopup.HorizontalOffset = original + 0.1;
            NotificationBellPopup.HorizontalOffset = original;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _viewModel.Sidebar.PropertyChanged -= OnSidebarPropertyChanged;
        _viewModel.Notifications.PropertyChanged -= OnNotificationsPropertyChanged;

        if (_approvalToastWindow is not null)
        {
            _approvalToastWindow.Close();
            _approvalToastWindow = null;
        }

        _viewModel.Shutdown();
        base.OnClosing(e);
    }
}
