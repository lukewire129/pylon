using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using AgentIde.Core.ViewModels.Features.Sidebar;

namespace AgentIde.App.Windows;

public partial class AddBotDialogWindow : Window
{
    private readonly LeftSidebarViewModel _viewModel;

    public AddBotDialogWindow(Window owner, LeftSidebarViewModel viewModel)
    {
        InitializeComponent();
        Owner = owner;
        _viewModel = viewModel;
        DataContext = viewModel;
        OwnedWindowPositioner.MatchOwnerBounds(this, owner);

        Loaded += OnLoaded;
        Closed += OnClosed;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        BotNameTextBox.Focus();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LeftSidebarViewModel.IsAddBotDialogOpen) && !_viewModel.IsAddBotDialogOpen)
        {
            Dispatcher.Invoke(Close);
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _viewModel.CancelAddBotCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        if (_viewModel.IsAddBotDialogOpen)
        {
            _viewModel.CancelAddBotCommand.Execute(null);
        }
    }
}
