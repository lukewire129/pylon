using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Views.Workspace;

/// <summary>
/// A terminal tab: its panes placed by the tab's layout tree (<see cref="TerminalTabViewModel.PaneLayout"/>), with a
/// draggable divider in every split. Every pane view is a child of one panel for its whole life; a split or a close
/// only moves the others. Moving a WebView2 to another parent would rebuild it (and repaint the terminal), so the
/// layout is computed here instead of nesting grids.
/// </summary>
public sealed class TerminalPaneLayoutView : UserControl
{
    private const double DividerThickness = 6;

    private readonly PaneLayoutPanel _panel;
    private readonly Dictionary<TerminalTabViewModel, TerminalTabView> _paneViews = new();
    private readonly Dictionary<TerminalPaneNode, Thumb> _dividers = new();
    private TerminalTabViewModel? _root;

    public TerminalPaneLayoutView()
    {
        _panel = new PaneLayoutPanel(this);
        SetResourceReference(BackgroundProperty, "AppCanvasBrush");
        Content = _panel;
        DataContextChanged += (_, e) => Bind(e.NewValue as TerminalTabViewModel);
        Unloaded += (_, _) => Bind(null);
        Loaded += (_, _) => Bind(DataContext as TerminalTabViewModel);
    }

    private void Bind(TerminalTabViewModel? root)
    {
        if (ReferenceEquals(root, _root))
        {
            return;
        }

        if (_root is not null)
        {
            _root.SplitPaneChanged -= OnLayoutChanged;
        }

        _root = root;
        if (_root is not null)
        {
            _root.SplitPaneChanged += OnLayoutChanged;
            Rebuild();
        }
    }

    private void OnLayoutChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess())
        {
            Rebuild();
        }
        else
        {
            Dispatcher.BeginInvoke(Rebuild);
        }
    }

    private void Rebuild()
    {
        if (_root is null)
        {
            return;
        }

        var layout = _root.PaneLayout;
        var panes = layout.Panes().ToList();

        // Views of panes that left the tab go (their WebView is disposed on Unloaded); the rest stay where they are.
        foreach (var gone in _paneViews.Keys.Where(p => !panes.Contains(p)).ToList())
        {
            _panel.Children.Remove(_paneViews[gone]);
            _paneViews.Remove(gone);
        }

        foreach (var pane in panes)
        {
            if (!_paneViews.ContainsKey(pane))
            {
                var view = new TerminalTabView { DataContext = pane };
                _paneViews[pane] = view;
                _panel.Children.Add(view);
            }
        }

        var splits = layout.Splits().ToList();
        foreach (var gone in _dividers.Keys.Where(n => !splits.Contains(n)).ToList())
        {
            _panel.Children.Remove(_dividers[gone]);
            _dividers.Remove(gone);
        }

        foreach (var split in splits)
        {
            if (!_dividers.TryGetValue(split, out var divider))
            {
                divider = CreateDivider(split);
                _dividers[split] = divider;
                _panel.Children.Add(divider);
            }

            divider.Cursor = split.Orientation == WorkspaceSplitOrientation.Vertical ? Cursors.SizeNS : Cursors.SizeWE;
        }

        _panel.InvalidateMeasure();
        _panel.InvalidateArrange();
    }

    private Thumb CreateDivider(TerminalPaneNode split)
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        var divider = new Thumb
        {
            Template = new ControlTemplate(typeof(Thumb)) { VisualTree = border },
            Focusable = false,
        };

        divider.DragDelta += (_, e) =>
        {
            var length = split.Orientation == WorkspaceSplitOrientation.Vertical
                ? _panel.LengthOf(split).Height
                : _panel.LengthOf(split).Width;
            if (length <= DividerThickness)
            {
                return;
            }

            var delta = split.Orientation == WorkspaceSplitOrientation.Vertical ? e.VerticalChange : e.HorizontalChange;
            split.Ratio += delta / (length - DividerThickness);
            _panel.InvalidateArrange();
        };

        return divider;
    }

    private sealed class PaneLayoutPanel : Panel
    {
        private readonly TerminalPaneLayoutView _owner;
        private readonly Dictionary<TerminalPaneNode, Size> _splitSizes = new();

        public PaneLayoutPanel(TerminalPaneLayoutView owner)
        {
            _owner = owner;
        }

        public Size LengthOf(TerminalPaneNode split) => _splitSizes.TryGetValue(split, out var size) ? size : default;

        protected override Size MeasureOverride(Size availableSize)
        {
            var size = new Size(
                double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
                double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);
            if (_owner._root is { } root)
            {
                Place(root.PaneLayout, new Rect(size), measure: true);
            }

            return size;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            _splitSizes.Clear();
            if (_owner._root is { } root)
            {
                Place(root.PaneLayout, new Rect(finalSize), measure: false);
            }

            return finalSize;
        }

        private void Place(TerminalPaneNode node, Rect rect, bool measure)
        {
            if (node.Pane is { } pane)
            {
                if (_owner._paneViews.TryGetValue(pane, out var view))
                {
                    Put(view, rect, measure);
                }

                return;
            }

            if (!measure)
            {
                _splitSizes[node] = rect.Size;
            }

            Rect first, divider, second;
            if (node.Orientation == WorkspaceSplitOrientation.Vertical)
            {
                var available = Math.Max(0, rect.Height - DividerThickness);
                var firstHeight = Math.Round(available * node.Ratio);
                first = new Rect(rect.X, rect.Y, rect.Width, firstHeight);
                divider = new Rect(rect.X, rect.Y + firstHeight, rect.Width, Math.Min(DividerThickness, rect.Height));
                second = new Rect(rect.X, divider.Bottom, rect.Width, Math.Max(0, available - firstHeight));
            }
            else
            {
                var available = Math.Max(0, rect.Width - DividerThickness);
                var firstWidth = Math.Round(available * node.Ratio);
                first = new Rect(rect.X, rect.Y, firstWidth, rect.Height);
                divider = new Rect(rect.X + firstWidth, rect.Y, Math.Min(DividerThickness, rect.Width), rect.Height);
                second = new Rect(divider.Right, rect.Y, Math.Max(0, available - firstWidth), rect.Height);
            }

            if (_owner._dividers.TryGetValue(node, out var thumb))
            {
                Put(thumb, divider, measure);
            }

            Place(node.First!, first, measure);
            Place(node.Second!, second, measure);
        }

        private static void Put(UIElement element, Rect rect, bool measure)
        {
            if (measure)
            {
                element.Measure(rect.Size);
            }
            else
            {
                element.Arrange(rect);
            }
        }
    }
}
