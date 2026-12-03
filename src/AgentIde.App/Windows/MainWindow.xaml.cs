using System.ComponentModel;
using System.Windows;
using AgentIde.Core.ViewModels.Features.Sidebar;
using AgentIde.Core.ViewModels.Shell;
using Wpf.Ui.Controls;

namespace AgentIde.App.Windows;

public partial class MainWindow : FluentWindow
{
    private readonly MainShellViewModel _viewModel;
    private bool _isModalDialogActive;

    public MainWindow(MainShellViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        Loaded += OnLoaded;
        _viewModel.Sidebar.PropertyChanged += OnSidebarPropertyChanged;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        await _viewModel.InitializeAsync();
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

    protected override void OnClosing(CancelEventArgs e)
    {
        _viewModel.Sidebar.PropertyChanged -= OnSidebarPropertyChanged;
        _viewModel.Shutdown();
        base.OnClosing(e);
    }
}
