using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using Pylon.Core.ViewModels.Shell;
using Wpf.Ui.Controls;

namespace Pylon.Windows;

public partial class SettingsDialogWindow : FluentWindow
{
    private readonly MainShellViewModel _shell;

    public SettingsDialogWindow(Window owner, MainShellViewModel shell)
    {
        InitializeComponent();
        Owner = owner;
        _shell = shell;
        DataContext = shell;
        _shell.PropertyChanged += OnShellPropertyChanged;
        Closed += OnWindowClosed;
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainShellViewModel.IsSettingsDialogOpen) && !_shell.IsSettingsDialogOpen)
        {
            Close();
        }
    }

    private void OnPickScratchRootClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "낙서장 폴더 선택",
            InitialDirectory = _shell.ScratchRootDisplay
        };
        if (dialog.ShowDialog(this) == true)
        {
            _shell.SetScratchRoot(dialog.FolderName);
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _shell.CloseSettingsCommand.Execute(null);
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _shell.PropertyChanged -= OnShellPropertyChanged;
        if (_shell.IsSettingsDialogOpen)
        {
            _shell.IsSettingsDialogOpen = false;
        }
    }
}
