using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Views.Workspace;

public partial class WorkspaceTileNodeView : UserControl
{
    private WorkspaceTileNode? _boundNode;

    public WorkspaceTileNodeView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += (_, _) => DetachNode();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachNode();
        if (DataContext is WorkspaceTileNode node)
        {
            _boundNode = node;
            _boundNode.PropertyChanged += OnNodePropertyChanged;
            UpdateLayoutFromNode();
        }
    }

    private void DetachNode()
    {
        if (_boundNode is not null)
        {
            _boundNode.PropertyChanged -= OnNodePropertyChanged;
            _boundNode = null;
        }
    }

    private void OnNodePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkspaceTileNode.IsSplit)
            or nameof(WorkspaceTileNode.IsLeaf)
            or nameof(WorkspaceTileNode.Orientation)
            or nameof(WorkspaceTileNode.First)
            or nameof(WorkspaceTileNode.Second)
            or nameof(WorkspaceTileNode.Content))
        {
            Dispatcher.Invoke(UpdateLayoutFromNode);
        }
    }

    private void UpdateLayoutFromNode()
    {
        if (_boundNode is null)
        {
            LeafHost.Visibility = Visibility.Collapsed;
            SplitGrid.Visibility = Visibility.Collapsed;
            return;
        }

        if (_boundNode.IsLeaf)
        {
            LeafHost.Visibility = Visibility.Visible;
            SplitGrid.Visibility = Visibility.Collapsed;
            return;
        }

        if (_boundNode.IsSplit)
        {
            LeafHost.Visibility = Visibility.Collapsed;
            SplitGrid.Visibility = Visibility.Visible;

            if (_boundNode.Orientation == WorkspaceSplitOrientation.Vertical)
            {
                Grid.SetRow(FirstHost, 0);
                Grid.SetRowSpan(FirstHost, 1);
                Grid.SetColumn(FirstHost, 0);
                Grid.SetColumnSpan(FirstHost, 3);

                Grid.SetRow(SecondHost, 2);
                Grid.SetRowSpan(SecondHost, 1);
                Grid.SetColumn(SecondHost, 0);
                Grid.SetColumnSpan(SecondHost, 3);

                FirstCol.Width = new GridLength(1, GridUnitType.Star);
                FirstCol.MinWidth = 0;
                SecondCol.Width = new GridLength(0);
                SecondCol.MinWidth = 0;

                FirstRow.Height = new GridLength(1, GridUnitType.Star);
                FirstRow.MinHeight = 120;
                SecondRow.Height = new GridLength(1, GridUnitType.Star);
                SecondRow.MinHeight = 120;

                VerticalSplitter.Visibility = Visibility.Collapsed;
                HorizontalSplitter.Visibility = Visibility.Visible;
            }
            else
            {
                Grid.SetRow(FirstHost, 0);
                Grid.SetRowSpan(FirstHost, 3);
                Grid.SetColumn(FirstHost, 0);
                Grid.SetColumnSpan(FirstHost, 1);

                Grid.SetRow(SecondHost, 0);
                Grid.SetRowSpan(SecondHost, 3);
                Grid.SetColumn(SecondHost, 2);
                Grid.SetColumnSpan(SecondHost, 1);

                FirstCol.Width = new GridLength(1, GridUnitType.Star);
                FirstCol.MinWidth = 160;
                SecondCol.Width = new GridLength(1, GridUnitType.Star);
                SecondCol.MinWidth = 160;

                FirstRow.Height = new GridLength(1, GridUnitType.Star);
                FirstRow.MinHeight = 0;
                SecondRow.Height = new GridLength(0);
                SecondRow.MinHeight = 0;

                VerticalSplitter.Visibility = Visibility.Visible;
                HorizontalSplitter.Visibility = Visibility.Collapsed;
            }
        }
    }

    /// <summary>
    /// Collects all visible leaf tiles and their on-screen DIP bounding rectangles
    /// for accurate drop-zone hit testing even over WebView2 HwndHost surfaces.
    /// </summary>
    public static void CollectVisibleLeafBounds(
        DependencyObject root,
        List<(WorkspaceTabViewModel Content, Rect DipRect)> results)
    {
        if (root is UIElement uiElement && !uiElement.IsVisible)
        {
            return;
        }

        if (root is WorkspaceTileNodeView tileView &&
            tileView.IsVisible &&
            tileView._boundNode is { IsLeaf: true, Content: not null } leafNode &&
            tileView.ActualWidth > 10 &&
            tileView.ActualHeight > 10)
        {
            try
            {
                var (invX, invY) = Pylon.Windows.DragGhostWindow.GetDpiInverseScale(tileView);
                var tl = tileView.PointToScreen(new Point(0, 0));
                var br = tileView.PointToScreen(new Point(tileView.ActualWidth, tileView.ActualHeight));
                var rect = new Rect(
                    tl.X * invX,
                    tl.Y * invY,
                    Math.Max(1, (br.X - tl.X) * invX),
                    Math.Max(1, (br.Y - tl.Y) * invY));
                results.Add((leafNode.Content, rect));
            }
            catch
            {
                // Ignore unloaded visual.
            }
            return;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            CollectVisibleLeafBounds(VisualTreeHelper.GetChild(root, i), results);
        }
    }
}
