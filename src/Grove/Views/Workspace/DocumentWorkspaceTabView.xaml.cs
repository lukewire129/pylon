using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Grove.Core.Core.Domain;
using Grove.Core.ViewModels.Features.Workspace;

namespace Grove.Views.Workspace;

public partial class DocumentWorkspaceTabView : UserControl
{
    public const string FileTreeNodeDragFormat = "GroveFileTreeNode";

    private DocumentWorkspaceTabViewModel? _boundVm;
    private Point _headerDragStartPoint;
    private bool _isHeaderDragPending;

    public DocumentWorkspaceTabView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachViewModel();
        if (DataContext is DocumentWorkspaceTabViewModel vm)
        {
            _boundVm = vm;
            _boundVm.PropertyChanged += OnBoundVmPropertyChanged;
            UpdateSplitLayout();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachViewModel();
    }

    private void DetachViewModel()
    {
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnBoundVmPropertyChanged;
            _boundVm = null;
        }
    }

    private void OnBoundVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DocumentWorkspaceTabViewModel.HasSplitPane)
            or nameof(DocumentWorkspaceTabViewModel.SplitPaneOrientation))
        {
            Dispatcher.Invoke(UpdateSplitLayout);
        }
    }

    private void UpdateSplitLayout()
    {
        if (_boundVm is null || !_boundVm.HasSplitPane)
        {
            Grid.SetRow(PrimaryDocumentHost, 0);
            Grid.SetRowSpan(PrimaryDocumentHost, 3);
            Grid.SetColumn(PrimaryDocumentHost, 0);
            Grid.SetColumnSpan(PrimaryDocumentHost, 3);

            PrimaryDocumentCol.Width = new GridLength(1, GridUnitType.Star);
            SplitDocumentCol.Width = new GridLength(0);
            PrimaryDocumentRow.Height = new GridLength(1, GridUnitType.Star);
            SplitDocumentRow.Height = new GridLength(0);

            DocumentVerticalSplitter.Visibility = Visibility.Collapsed;
            DocumentHorizontalSplitter.Visibility = Visibility.Collapsed;
            SplitDocumentContainer.Visibility = Visibility.Collapsed;
            return;
        }

        SplitDocumentContainer.Visibility = Visibility.Visible;

        if (_boundVm.SplitPaneOrientation == WorkspaceSplitOrientation.Vertical)
        {
            Grid.SetRow(PrimaryDocumentHost, 0);
            Grid.SetRowSpan(PrimaryDocumentHost, 1);
            Grid.SetColumn(PrimaryDocumentHost, 0);
            Grid.SetColumnSpan(PrimaryDocumentHost, 3);

            Grid.SetRow(SplitDocumentContainer, 2);
            Grid.SetRowSpan(SplitDocumentContainer, 1);
            Grid.SetColumn(SplitDocumentContainer, 0);
            Grid.SetColumnSpan(SplitDocumentContainer, 3);

            PrimaryDocumentCol.Width = new GridLength(1, GridUnitType.Star);
            SplitDocumentCol.Width = new GridLength(0);
            PrimaryDocumentRow.Height = new GridLength(1, GridUnitType.Star);
            SplitDocumentRow.Height = new GridLength(1, GridUnitType.Star);

            DocumentVerticalSplitter.Visibility = Visibility.Collapsed;
            DocumentHorizontalSplitter.Visibility = Visibility.Visible;
        }
        else
        {
            Grid.SetRow(PrimaryDocumentHost, 0);
            Grid.SetRowSpan(PrimaryDocumentHost, 3);
            Grid.SetColumn(PrimaryDocumentHost, 0);
            Grid.SetColumnSpan(PrimaryDocumentHost, 1);

            Grid.SetRow(SplitDocumentContainer, 0);
            Grid.SetRowSpan(SplitDocumentContainer, 3);
            Grid.SetColumn(SplitDocumentContainer, 2);
            Grid.SetColumnSpan(SplitDocumentContainer, 1);

            PrimaryDocumentCol.Width = new GridLength(1, GridUnitType.Star);
            SplitDocumentCol.Width = new GridLength(1, GridUnitType.Star);
            PrimaryDocumentRow.Height = new GridLength(1, GridUnitType.Star);
            SplitDocumentRow.Height = new GridLength(0);

            DocumentVerticalSplitter.Visibility = Visibility.Visible;
            DocumentHorizontalSplitter.Visibility = Visibility.Collapsed;
        }
    }

    private void OnPanePreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _boundVm?.NotifyPaneFocused();
    }

    private void OnHeaderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _boundVm?.NotifyPaneFocused();

        if (e.ClickCount == 2 && _boundVm is not null)
        {
            _isHeaderDragPending = false;
            if (Window.GetWindow(this) is Grove.Windows.MainWindow mainWindow)
            {
                mainWindow.PopoutTile(_boundVm);
                e.Handled = true;
                return;
            }
        }

        _headerDragStartPoint = e.GetPosition(this);
        _isHeaderDragPending = true;
    }

    private void OnHeaderMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isHeaderDragPending || e.LeftButton != MouseButtonState.Pressed || _boundVm is null)
        {
            _isHeaderDragPending = false;
            return;
        }

        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _headerDragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _headerDragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _isHeaderDragPending = false;
        var mainWindow = (Window.GetWindow(this) as Grove.Windows.MainWindow)
            ?? (Application.Current?.MainWindow as Grove.Windows.MainWindow);
        if (mainWindow is not null)
        {
            mainWindow.BeginTileDrag(
                this,
                _boundVm,
                _boundVm.DocumentTitle,
                _boundVm.DocumentSubtitle,
                sourceElement: PrimaryDocumentHost,
                dimTarget: PrimaryDocumentHost);
        }
        else
        {
            var data = new DataObject(Grove.Windows.MainWindow.TabDragFormat, _boundVm.RootTab);
            DragDrop.DoDragDrop(this, data, DragDropEffects.Move);
        }
    }

    private void OnPaneDragOver(object sender, DragEventArgs e)
    {
        if (!TryGetDraggedFileNode(e.Data, out var node) || node.IsDirectory)
        {
            e.Effects = DragDropEffects.None;
            DropOverlay.Visibility = Visibility.Collapsed;
            e.Handled = true;
            return;
        }

        e.Effects = DragDropEffects.Copy;
        var orientation = ResolveDropOrientation(e);
        DropOverlayLabel.Text = orientation == WorkspaceSplitOrientation.Vertical
            ? $"'{node.Name}' 위/아래로 분할 열기"
            : $"'{node.Name}' 좌/우로 분할 열기";
        DropOverlay.Visibility = Visibility.Visible;
        e.Handled = true;
    }

    private void OnPaneDragLeave(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
    }

    private void OnPaneDrop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (_boundVm is null || !TryGetDraggedFileNode(e.Data, out var node) || node.IsDirectory)
        {
            return;
        }

        var orientation = ResolveDropOrientation(e);
        _boundVm.RequestDropFile(node, orientation);
        e.Handled = true;
    }

    private WorkspaceSplitOrientation ResolveDropOrientation(DragEventArgs e)
    {
        var pos = e.GetPosition(PrimaryDocumentHost);
        var height = PrimaryDocumentHost.ActualHeight;
        // Dropping in the bottom 35% splits top/bottom; otherwise splits left/right.
        return height > 0 && pos.Y >= height * 0.65
            ? WorkspaceSplitOrientation.Vertical
            : WorkspaceSplitOrientation.Horizontal;
    }

    private static bool TryGetDraggedFileNode(IDataObject data, out FileTreeNode node)
    {
        if (data.GetDataPresent(FileTreeNodeDragFormat) &&
            data.GetData(FileTreeNodeDragFormat) is FileTreeNode dragged)
        {
            node = dragged;
            return true;
        }

        node = null!;
        return false;
    }
}
