using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Pylon.Core.ViewModels.Features.Plugins;
using Pylon.Windows;

namespace Pylon.Views.Plugins;

/// <summary>
/// Full-size plugin catalog shown in place of the workspace area: just the cards.
/// Clicking a card opens that plugin's popup (description, install / remove, and its settings).
/// </summary>
public partial class PluginCatalogView : UserControl
{
    public PluginCatalogView()
    {
        InitializeComponent();
        DataContext = App.PluginSidebar;
    }

    private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            Focus();
        }
    }

    private void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem { DataContext: PluginItemViewModel item } || DataContext is not PluginSidebarViewModel vm)
        {
            return;
        }

        e.Handled = true;
        vm.SelectedItem = item;
        PluginDetailWindow.ShowFor(Window.GetWindow(this), vm);
        vm.SelectedItem = null; // nothing stays "open" behind the catalog once the popup is closed
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is PluginSidebarViewModel vm)
        {
            e.Handled = true;
            vm.CloseCatalogCommand.Execute(null);
        }
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PluginSidebarViewModel vm)
        {
            return;
        }

        try
        {
            System.IO.Directory.CreateDirectory(vm.PluginsDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{vm.PluginsDirectory}\"") { UseShellExecute = true });
        }
        catch
        {
            vm.Message = "플러그인 폴더를 열 수 없습니다.";
        }
    }
}
