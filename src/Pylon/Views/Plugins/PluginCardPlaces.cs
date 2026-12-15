using System.Windows;
using Pylon.Core.Plugins;
using Pylon.Core.Plugins.Cards;
using Pylon.Windows;

namespace Pylon.Views.Plugins;

/// <summary>
/// Opens plugin cards where the user last put them: a window, or the fixed panel in the main window.
/// A card is in one place at a time. Only the user moves it; a plugin cannot.
/// </summary>
public static class PluginCardPlaces
{
    private static MainWindow? Main => Application.Current?.MainWindow as MainWindow;

    public static void Show(Window? owner, PluginCardInfo info, string? focusItemId = null)
    {
        if (PluginCardWindow.TryShowExisting(info.PluginId, focusItemId))
        {
            return;
        }

        if (App.CardPlacements?.PrefersPanel(info.PluginId) == true && Main is { } main)
        {
            ShowInPanel(main, info, focusItemId);
            return;
        }

        PluginCardWindow.OpenNew(owner, info, focusItemId);
    }

    public static void MoveToPanel(PluginCardInfo info)
    {
        if (Main is { } main)
        {
            ShowInPanel(main, info, null);
        }
    }

    public static void MoveToWindow(PluginCardInfo info)
    {
        App.CardPlacements?.PutInWindow(info.PluginId);
        PluginCardWindow.OpenNew(Main, info, null);
    }

    /// <summary>Brings a window up even when a Windows toast asked for it while another app was in front.</summary>
    public static void Surface(Window window)
    {
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Topmost = true;
        window.Topmost = false;
        window.Activate();
    }

    private static void ShowInPanel(MainWindow main, PluginCardInfo info, string? focusItemId)
    {
        App.CardPlacements?.PutInPanel(info.PluginId);
        main.ShowPluginCard(info, focusItemId);
        if (!main.IsActive)
        {
            Surface(main);
        }
    }
}
