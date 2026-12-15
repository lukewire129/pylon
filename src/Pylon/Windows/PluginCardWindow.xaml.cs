using System.Windows;
using System.Windows.Input;
using Pylon.Core.Plugins;
using Pylon.Views.Plugins;
using Wpf.Ui.Controls;

namespace Pylon.Windows;

/// <summary>One plugin card in its own window. <see cref="PluginCardPlaces"/> decides when a card goes here.</summary>
public partial class PluginCardWindow : FluentWindow
{
    private static readonly Dictionary<string, PluginCardWindow> Open = new(StringComparer.Ordinal);

    private readonly PluginCardInfo _info;
    private readonly PluginCardView _card;

    /// <summary>Surfaces the card's window if it has one.</summary>
    public static bool TryShowExisting(string pluginId, string? focusItemId)
    {
        if (!Open.TryGetValue(pluginId, out var existing))
        {
            return false;
        }

        PluginCardPlaces.Surface(existing);
        existing._card.ShowAgain(focusItemId);
        return true;
    }

    public static void OpenNew(Window? owner, PluginCardInfo info, string? focusItemId)
    {
        var window = new PluginCardWindow(owner, info, focusItemId);
        Open[info.PluginId] = window;
        window.Show();
        PluginCardPlaces.Surface(window);
    }

    private PluginCardWindow(Window? owner, PluginCardInfo info, string? focusItemId)
    {
        InitializeComponent();
        if (owner is not null && owner.IsVisible)
        {
            Owner = owner;
        }

        _info = info;
        Title = info.Title;
        CardTitleBar.Title = info.Title;
        _card = new PluginCardView(info, focusItemId);
        CardHost.Content = _card;
        Closed += OnWindowClosed;
    }

    private void OnMoveToPanelClick(object sender, RoutedEventArgs e)
    {
        Close();
        PluginCardPlaces.MoveToPanel(_info);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_card.TryHandleReloadKey(e))
        {
            return;
        }

        // Esc belongs to the page (e.g. clearing a search box); only close when focus is not inside it.
        if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None && !_card.IsPageFocused)
        {
            e.Handled = true;
            Close();
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        Open.Remove(_info.PluginId);
        _card.CloseCard();
    }
}
