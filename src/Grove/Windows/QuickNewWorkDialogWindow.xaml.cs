using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using Grove.Core.ViewModels.Shell;
using Wpf.Ui.Controls;

namespace Grove.Windows;

public partial class QuickNewWorkDialogWindow : FluentWindow
{
    private readonly MainShellViewModel _viewModel;

    public QuickNewWorkDialogWindow(Window owner, MainShellViewModel viewModel)
    {
        InitializeComponent();
        Owner = owner;
        _viewModel = viewModel;
        DataContext = viewModel;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Loaded += (_, _) => WorkNameInput.Focus();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainShellViewModel.IsQuickNewWorkDialogOpen) && !_viewModel.IsQuickNewWorkDialogOpen)
        {
            Close();
        }
    }

    private void OnNameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _viewModel.ConfirmQuickNewWorkCommand.CanExecute(null))
        {
            _viewModel.ConfirmQuickNewWorkCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _viewModel.CancelQuickNewWorkCommand.Execute(null);
            e.Handled = true;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        if (_viewModel.IsQuickNewWorkDialogOpen)
        {
            _viewModel.CancelQuickNewWorkCommand.Execute(null);
        }

        base.OnClosing(e);
    }
}
