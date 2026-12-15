using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Pylon.Core.ViewModels.Features.Plugins;
using Pylon.Views.Plugins;
using Wpf.Ui.Controls;

namespace Pylon.Windows;

/// <summary>
/// Popup of one plugin opened from the catalog card: the description page (install / remove / on-off / logs)
/// and, switched in the same popup, its settings page.
/// </summary>
public partial class PluginDetailWindow : FluentWindow
{
    private readonly PluginSidebarViewModel _viewModel;
    private readonly DispatcherTimer _logTimer;

    public static void ShowFor(Window? owner, PluginSidebarViewModel viewModel)
    {
        new PluginDetailWindow(owner, viewModel).ShowDialog();
    }

    private PluginDetailWindow(Window? owner, PluginSidebarViewModel viewModel)
    {
        InitializeComponent();
        if (owner is not null && owner.IsVisible)
        {
            Owner = owner;
        }

        _viewModel = viewModel;
        DataContext = viewModel;

        _viewModel.SettingsRequested += OnSettingsRequested;
        _viewModel.RefreshLogs();
        // Plugin output arrives on background threads without a change notification, so poll the log text.
        _logTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _logTimer.Tick += (_, _) => _viewModel.RefreshLogs();
        _logTimer.Start();
        Closed += (_, _) =>
        {
            _logTimer.Stop();
            _viewModel.SettingsRequested -= OnSettingsRequested;
        };
    }

    private void OnSettingsRequested(PluginItemViewModel item) => ShowPage(settings: true);

    private void OnToggleClick(object sender, RoutedEventArgs e) => PluginToggle.Apply(sender, _viewModel);

    private void OnBackClick(object sender, RoutedEventArgs e) => ShowPage(settings: false);

    /// <summary>
    /// This popup is modal: while it is open every window that was there before it is locked. A card window that was
    /// already open would come to the front and not react, not even to its close button, and a card in the fixed
    /// panel sits in the locked main window. So the popup goes first, and the card opens once the lock is off.
    /// </summary>
    private void OnOpenCardClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not PluginItemViewModel item)
        {
            return;
        }

        Close();
        Dispatcher.BeginInvoke(() => _viewModel.OpenCardCommand.Execute(item));
    }

    private void ShowPage(bool settings)
    {
        SettingsPage.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        DetailPage.Visibility = settings ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Esc inside a text box belongs to the box; otherwise it steps back (settings -> description -> closed).
        if (e.Key != Key.Escape || e.OriginalSource is System.Windows.Controls.TextBox)
        {
            return;
        }

        e.Handled = true;
        if (SettingsPage.Visibility == Visibility.Visible)
        {
            ShowPage(settings: false);
        }
        else
        {
            Close();
        }
    }

    private void OnLogTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        => (sender as System.Windows.Controls.TextBox)?.ScrollToEnd();
}
