using System.Windows;
using Pylon.Core.Plugins;

namespace Pylon.Windows;

/// <summary>The right column shows either the inspector or the fixed plugin panel. Without panel cards it is only the inspector.</summary>
public partial class MainWindow
{
    private bool _isPluginPanelPicked;

    private void InitializePluginPanel()
    {
        PluginPanel.HasCardsChanged += UpdateRightPane;
        if (App.Plugins is not { } plugins)
        {
            return;
        }

        // Raised from the plugin service's threads.
        Action sync = () => Dispatcher.BeginInvoke(() => PluginPanel.SyncWithPlugins(plugins));
        plugins.Changed += sync;
        Closed += (_, _) => plugins.Changed -= sync;
        sync();
    }

    public void ShowPluginCard(PluginCardInfo info, string? focusItemId)
    {
        PluginPanel.ShowCard(info, focusItemId);
        _viewModel.IsRightInspectorVisible = true;
        PickRightPane(plugins: true);
    }

    private void OnRightPaneInspectorTabClick(object sender, RoutedEventArgs e) => PickRightPane(plugins: false);

    private void OnRightPanePluginTabClick(object sender, RoutedEventArgs e) => PickRightPane(plugins: true);

    private void PickRightPane(bool plugins)
    {
        _isPluginPanelPicked = plugins;
        UpdateRightPane();
    }

    private void UpdateRightPane()
    {
        if (!PluginPanel.HasCards)
        {
            _isPluginPanelPicked = false;
        }

        RightPaneTabs.Visibility = PluginPanel.HasCards ? Visibility.Visible : Visibility.Collapsed;
        InspectorContent.Visibility = _isPluginPanelPicked ? Visibility.Collapsed : Visibility.Visible;
        PluginPanel.Visibility = _isPluginPanelPicked ? Visibility.Visible : Visibility.Collapsed;
        MarkTab(RightPaneInspectorTab, !_isPluginPanelPicked);
        MarkTab(RightPanePluginTab, _isPluginPanelPicked);
    }

    private static void MarkTab(System.Windows.Controls.Button tab, bool picked)
    {
        if (picked)
        {
            tab.SetResourceReference(BackgroundProperty, "AppElevatedBrush");
            tab.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
        }
        else
        {
            tab.ClearValue(BackgroundProperty);
            tab.ClearValue(ForegroundProperty);
        }
    }
}
