using System.Windows.Controls.Primitives;
using Pylon.Core.ViewModels.Features.Plugins;

namespace Pylon.Views.Plugins;

/// <summary>Click handling of a plugin's on/off switch (catalog card and popup).</summary>
internal static class PluginToggle
{
    public static void Apply(object sender, PluginSidebarViewModel? viewModel)
    {
        if (sender is not ToggleButton { DataContext: PluginItemViewModel item } toggle)
        {
            return;
        }

        viewModel?.ToggleCommand.Execute(item);
        // The click already flipped the switch; if the plugin could not be switched, show its real state again.
        toggle.GetBindingExpression(ToggleButton.IsCheckedProperty)?.UpdateTarget();
    }
}
