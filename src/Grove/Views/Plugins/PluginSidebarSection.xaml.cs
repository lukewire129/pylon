using System.Windows;
using System.Windows.Controls;
using Grove.Windows;

namespace Grove.Views.Plugins;

public partial class PluginSidebarSection : UserControl
{
    public PluginSidebarSection()
    {
        InitializeComponent();
        // The section owns its own view model so the existing sidebar view model stays untouched.
        // Set explicitly: this control sits inside LeftSidebarView and would otherwise inherit its DataContext.
        DataContext = App.PluginSidebar;
    }

    private void OnOpenManagerClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is Grove.Core.ViewModels.Features.Plugins.PluginSidebarViewModel vm)
        {
            PluginManagerWindow.ShowSingle(Window.GetWindow(this), vm);
        }
    }
}
