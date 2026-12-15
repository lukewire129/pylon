using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Pylon.Core.Plugins;

namespace Pylon.Views.Plugins;

/// <summary>
/// The fixed panel in the main window's right column: plugin cards that belong to no project, so they stay
/// when the user moves between projects. Shows one card at a time. See <see cref="PluginCardPlaces"/>.
/// </summary>
public partial class PluginPanelView : UserControl
{
    private sealed record PanelCard(PluginCardInfo Info, PluginCardView View)
    {
        public string Title => Info.Title;
    }

    private readonly ObservableCollection<PanelCard> _cards = [];
    private HashSet<string>? _toRestore;

    /// <summary>The panel got its first card or lost its last one.</summary>
    public event Action? HasCardsChanged;

    public bool HasCards => _cards.Count > 0;

    public PluginPanelView()
    {
        InitializeComponent();
        CardPicker.ItemsSource = _cards;
    }

    public void ShowCard(PluginCardInfo info, string? focusItemId)
    {
        if (Find(info.PluginId) is { } existing)
        {
            CardPicker.SelectedItem = existing;
            existing.View.ShowAgain(focusItemId);
            return;
        }

        CardPicker.SelectedItem = Add(info, focusItemId);
    }

    /// <summary>
    /// Follows the plugin list: cards from the last run come back once their plugin is known, and a card whose
    /// plugin was uninstalled goes away. A plugin that is only off or broken keeps its card.
    /// </summary>
    public void SyncWithPlugins(IPluginService plugins)
    {
        _toRestore ??= new HashSet<string>(App.CardPlacements?.OpenInPanel ?? [], StringComparer.Ordinal);
        var installed = plugins.Plugins.Where(p => p.IsInstalled).Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in App.CardPlacements?.OpenInPanel ?? [])
        {
            if (_toRestore.Contains(id) && installed.Contains(id) && plugins.GetCard(id) is { } info)
            {
                _toRestore.Remove(id);
                if (Find(id) is null)
                {
                    Add(info, null);
                }
            }
        }

        foreach (var card in _cards.Where(c => !installed.Contains(c.Info.PluginId)).ToList())
        {
            App.CardPlacements?.CloseInPanel(card.Info.PluginId);
            Remove(card);
        }

        CardPicker.SelectedItem ??= _cards.FirstOrDefault();
    }

    private PanelCard? Find(string pluginId)
        => _cards.FirstOrDefault(c => string.Equals(c.Info.PluginId, pluginId, StringComparison.Ordinal));

    private PanelCard Add(PluginCardInfo info, string? focusItemId)
    {
        var card = new PanelCard(info, new PluginCardView(info, focusItemId) { Visibility = Visibility.Collapsed });
        CardHost.Children.Add(card.View);
        _cards.Add(card);
        if (_cards.Count == 1)
        {
            HasCardsChanged?.Invoke();
        }

        return card;
    }

    private void Remove(PanelCard card)
    {
        var wasPicked = ReferenceEquals(CardPicker.SelectedItem, card);
        _cards.Remove(card);
        CardHost.Children.Remove(card.View);
        card.View.CloseCard();
        if (wasPicked)
        {
            CardPicker.SelectedItem = _cards.FirstOrDefault();
        }

        if (_cards.Count == 0)
        {
            HasCardsChanged?.Invoke();
        }
    }

    private void OnCardPicked(object sender, SelectionChangedEventArgs e)
    {
        foreach (var card in _cards)
        {
            card.View.Visibility = ReferenceEquals(card, CardPicker.SelectedItem) ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void OnMoveToWindowClick(object sender, RoutedEventArgs e)
    {
        if (CardPicker.SelectedItem is PanelCard card)
        {
            Remove(card);
            PluginCardPlaces.MoveToWindow(card.Info);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        if (CardPicker.SelectedItem is PanelCard card)
        {
            App.CardPlacements?.CloseInPanel(card.Info.PluginId);
            Remove(card);
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        => (CardPicker.SelectedItem as PanelCard)?.View.TryHandleReloadKey(e);
}
