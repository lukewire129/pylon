using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using Grove.Core.ViewModels.Shell;
using Wpf.Ui.Controls;

namespace Grove.Windows;

public partial class QuickNewTicketDialogWindow : FluentWindow
{
    private readonly MainShellViewModel _viewModel;

    public QuickNewTicketDialogWindow(Window owner, MainShellViewModel viewModel)
    {
        InitializeComponent();
        Owner = owner;
        _viewModel = viewModel;
        DataContext = viewModel;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Loaded += (_, _) => TicketNameInput.Focus();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainShellViewModel.IsQuickNewTicketDialogOpen) && !_viewModel.IsQuickNewTicketDialogOpen)
        {
            Close();
        }
    }

    private void OnNameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _viewModel.ConfirmQuickNewTicketCommand.CanExecute(null))
        {
            _viewModel.ConfirmQuickNewTicketCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _viewModel.CancelQuickNewTicketCommand.Execute(null);
            e.Handled = true;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        if (_viewModel.IsQuickNewTicketDialogOpen)
        {
            _viewModel.CancelQuickNewTicketCommand.Execute(null);
        }

        base.OnClosing(e);
    }
}
