using System.ComponentModel;
using System.Windows;
using AgentIde.Core.ViewModels.Shell;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace AgentIde.App.Windows;

public partial class MainWindow : FluentWindow
{
    private readonly MainShellViewModel _viewModel;

    public MainWindow(MainShellViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        ApplicationThemeManager.Apply(ApplicationTheme.Dark, WindowBackdropType.None);
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        await _viewModel.InitializeAsync();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _viewModel.Shutdown();
        base.OnClosing(e);
    }
}
