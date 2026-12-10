using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using Grove.Core.ViewModels.Features.Sidebar;
using Wpf.Ui.Controls;

namespace Grove.Windows;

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

public partial class AddWorktreeDialogWindow : FluentWindow
{
    private readonly LeftSidebarViewModel _viewModel;
    private bool _isClosing;

    public AddWorktreeDialogWindow(Window owner, LeftSidebarViewModel viewModel)
    {
        InitializeComponent();
        Owner = owner;
        _viewModel = viewModel;
        DataContext = viewModel;

        Loaded += OnLoaded;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Activate();
        FocusActiveInput();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LeftSidebarViewModel.IsAddWorktreeDialogOpen) && !_viewModel.IsAddWorktreeDialogOpen)
        {
            if (_isClosing)
            {
                return;
            }

            _isClosing = true;
            if (Dispatcher.CheckAccess())
            {
                try
                {
                    Close();
                }
                catch
                {
                    // Ignore if window is already closing/closed.
                }
            }
            else
            {
                Dispatcher.BeginInvoke(() =>
                {
                    try
                    {
                        Close();
                    }
                    catch
                    {
                        // Ignore if window is already closing/closed.
                    }
                });
            }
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

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        _isClosing = true;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        if (_viewModel.IsAddWorktreeDialogOpen)
        {
            _viewModel.CancelAddWorktreeCommand.Execute(null);
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        Loaded -= OnLoaded;
        Closing -= OnWindowClosing;
        Closed -= OnWindowClosed;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        DataContext = null;
    }
}
