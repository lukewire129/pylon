using System.Windows;
using System.Windows.Controls;
using Grove.Core.Core.Plugins;
using Grove.Core.ViewModels.Features.Plugins;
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
        Loaded += (_, _) => { if (DataContext is PluginSidebarViewModel vm) vm.CardRequested += OnCardRequested; };
        Unloaded += (_, _) => { if (DataContext is PluginSidebarViewModel vm) vm.CardRequested -= OnCardRequested; };
    }

    private void OnCardRequested(PluginCardInfo card) => PluginCardWindow.ShowFor(Window.GetWindow(this), card);

    private void OnOpenManagerClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is PluginSidebarViewModel vm)
        {
            PluginManagerWindow.ShowSingle(Window.GetWindow(this), vm);
        }
    }
}
