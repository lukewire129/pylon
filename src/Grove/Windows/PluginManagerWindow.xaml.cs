using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Grove.Core.ViewModels.Features.Plugins;
using Wpf.Ui.Controls;

namespace Grove.Windows;

/// <summary>Non-modal plugin manager: list, on/off, details and live logs. One instance at a time.</summary>
public partial class PluginManagerWindow : FluentWindow
{
    private static PluginManagerWindow? _instance;
    private readonly DispatcherTimer _logTimer;
    private readonly PluginSidebarViewModel _viewModel;

    public static void ShowSingle(Window? owner, PluginSidebarViewModel viewModel)
    {
        if (_instance is not null)
        {
            _instance.Activate();
            return;
        }

        _instance = new PluginManagerWindow(owner, viewModel);
        _instance.Show();
    }

    private PluginManagerWindow(Window? owner, PluginSidebarViewModel viewModel)
    {
        InitializeComponent();
        if (owner is not null && owner.IsVisible)
        {
            Owner = owner;
        }

        _viewModel = viewModel;
        DataContext = viewModel;
        _viewModel.SelectedItem ??= _viewModel.Items.FirstOrDefault();

        // Plugin output arrives on background threads without a change notification, so poll the log text.
        _logTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _logTimer.Tick += (_, _) => _viewModel.RefreshLogs();
        _logTimer.Start();
        Closed += OnWindowClosed;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _logTimer.Stop();
        _instance = null;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    private void OnLogTextChanged(object sender, TextChangedEventArgs e)
        => (sender as System.Windows.Controls.TextBox)?.ScrollToEnd();

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(_viewModel.PluginsDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_viewModel.PluginsDirectory}\"") { UseShellExecute = true });
        }
        catch
        {
            _viewModel.Message = "플러그인 폴더를 열 수 없습니다.";
        }
    }
}
