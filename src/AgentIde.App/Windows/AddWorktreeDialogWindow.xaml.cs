using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using AgentIde.Core.ViewModels.Features.Sidebar;

namespace AgentIde.App.Windows;

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is bool b && !b;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is bool b && !b;
    }
}

public partial class AddWorktreeDialogWindow : Window
{
    private readonly LeftSidebarViewModel _viewModel;

    public AddWorktreeDialogWindow(Window owner, LeftSidebarViewModel viewModel)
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
        FocusActiveInput();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LeftSidebarViewModel.IsAddWorktreeDialogOpen) && !_viewModel.IsAddWorktreeDialogOpen)
        {
            Dispatcher.Invoke(Close);
            return;
        }

        if (e.PropertyName == nameof(LeftSidebarViewModel.WorktreeDialogMode))
        {
            Dispatcher.BeginInvoke(FocusActiveInput);
        }
    }

    private void FocusActiveInput()
    {
        if (_viewModel.IsNewBranchOnlyMode)
        {
            BranchOnlyNameTextBox.Focus();
            return;
        }

        WorktreeNameTextBox.Focus();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _viewModel.CancelAddWorktreeCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        if (_viewModel.IsAddWorktreeDialogOpen)
        {
            _viewModel.CancelAddWorktreeCommand.Execute(null);
        }
    }
}
