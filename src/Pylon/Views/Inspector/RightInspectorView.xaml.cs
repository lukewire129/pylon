using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Pylon.Core.Domain;
using Pylon.Core.ViewModels.Features.Inspector;
using Wpf.Ui.Controls;

namespace Pylon.Views.Inspector;

public partial class RightInspectorView : UserControl
{
    private Point _fileDragStartPoint;
    private FileTreeNode? _pendingDragFileNode;

    public RightInspectorView()
    {
        InitializeComponent();
    }

    private void OnFileTreePreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _fileDragStartPoint = e.GetPosition(WorkspaceFileTree);
        _pendingDragFileNode = null;

        var originalSource = e.OriginalSource as DependencyObject;
        var item = FindVisualParent<System.Windows.Controls.TreeViewItem>(originalSource);
        if (item is not null)
        {
            if (item.DataContext is FileTreeNode node && !node.IsDirectory && !node.IsPlaceholder)
            {
                if (e.ClickCount == 2)
                {
                    item.IsSelected = true;
                    if (DataContext is RightInspectorViewModel vm)
                    {
                        vm.OpenFileNodeCommand.Execute(node);
                    }
                    e.Handled = true;
                    return;
                }

                _pendingDragFileNode = node;
            }
            return;
        }

        if (FindVisualParent<ScrollBar>(originalSource) is null)
        {
            ClearFileTreeSelection();
        }
    }

    private void OnFileTreePreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _pendingDragFileNode is null)
        {
            return;
        }

        var currentPos = e.GetPosition(WorkspaceFileTree);
        if (Math.Abs(currentPos.X - _fileDragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(currentPos.Y - _fileDragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var draggedNode = _pendingDragFileNode;
        _pendingDragFileNode = null;

        if (Window.GetWindow(this) is Pylon.Windows.MainWindow mainWindow)
        {
            mainWindow.BeginFileDrag(draggedNode);
        }
        else
        {
            var data = new DataObject(Pylon.Views.Workspace.DocumentWorkspaceTabView.FileTreeNodeDragFormat, draggedNode);
            DragDrop.DoDragDrop(WorkspaceFileTree, data, DragDropEffects.Copy);
        }
    }

    private void OnFileTreePreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _pendingDragFileNode = null;
    }

    private void OnFileTreePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        if (WorkspaceFileTree.SelectedItem is FileTreeNode node &&
            !node.IsDirectory &&
            !node.IsPlaceholder &&
            DataContext is RightInspectorViewModel vm)
        {
            vm.OpenFileNodeCommand.Execute(node);
            e.Handled = true;
        }
    }

    private async void OnFileTreeItemExpanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.OriginalSource))
        {
            return;
        }

        if (sender is System.Windows.Controls.TreeViewItem { DataContext: FileTreeNode node } &&
            node.IsDirectory &&
            node.HasUnloadedChildren &&
            DataContext is RightInspectorViewModel vm)
        {
            await vm.LoadDirectoryChildrenAsync(node);
        }
    }

    private void OnFileTreePreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var originalSource = e.OriginalSource as DependencyObject;
        var item = FindVisualParent<System.Windows.Controls.TreeViewItem>(originalSource);
        if (item is not null)
        {
            item.IsSelected = true;
            item.Focus();
            return;
        }

        if (FindVisualParent<ScrollBar>(originalSource) is null)
        {
            ClearFileTreeSelection();
        }
    }

    private void OnFileTreeSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        // Single-click selects the item (and allows dragging files into workspace tiles);
        // double-click or Enter opens the file.
    }

    private void OnFileTreeContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var target = ResolveTargetNode();
        FileTreeOpenExternalMenuItem.Visibility = target is not null && !target.IsDirectory
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OnFileTreeOpenExternalClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not RightInspectorViewModel vm)
        {
            return;
        }

        vm.OpenFileTreeTargetWithDefaultApp(ResolveTargetNode());
    }

    private async void OnFileTreeNewFileClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not RightInspectorViewModel vm)
        {
            return;
        }

        var parentDir = ResolveTargetParentDirectory(vm);
        if (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(parentDir))
        {
            return;
        }

        var name = PromptForName("새 파일", "생성할 파일 이름을 입력하세요 (예: Notes.md)", parentDir);
        if (!string.IsNullOrWhiteSpace(name))
        {
            await vm.CreateFileInDirectoryAsync(parentDir, name);
        }
    }

    private async void OnFileTreeNewFolderClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not RightInspectorViewModel vm)
        {
            return;
        }

        var parentDir = ResolveTargetParentDirectory(vm);
        if (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(parentDir))
        {
            return;
        }

        var name = PromptForName("새 폴더", "생성할 폴더 이름을 입력하세요", parentDir);
        if (!string.IsNullOrWhiteSpace(name))
        {
            await vm.CreateFolderInDirectoryAsync(parentDir, name);
        }
    }

    private void OnFileTreeCopyClick(object sender, RoutedEventArgs e)
    {
        var fullPath = ResolveTargetFullPath();
        if (string.IsNullOrWhiteSpace(fullPath) || (!File.Exists(fullPath) && !Directory.Exists(fullPath)))
        {
            return;
        }

        try
        {
            var files = new StringCollection { fullPath };
            Clipboard.SetFileDropList(files);
        }
        catch
        {
            // Ignore transient clipboard lock errors.
        }
    }

    private void OnFileTreeCopyPathClick(object sender, RoutedEventArgs e)
    {
        var fullPath = ResolveTargetFullPath();
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        try
        {
            Clipboard.SetText(fullPath);
        }
        catch
        {
            // Ignore transient clipboard lock errors.
        }
    }

    private void OnFileTreeRevealInExplorerClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not RightInspectorViewModel vm)
        {
            return;
        }

        vm.OpenFileTreeTargetInExplorer(ResolveTargetNode());
    }

    private FileTreeNode? ResolveTargetNode()
    {
        var node = WorkspaceFileTree.SelectedItem as FileTreeNode;
        return node is not null && !node.IsVirtual && !node.IsPlaceholder && !string.IsNullOrWhiteSpace(node.FullPath)
            ? node
            : null;
    }

    private string? ResolveTargetFullPath()
    {
        var node = ResolveTargetNode();
        if (node is not null)
        {
            return node.FullPath;
        }

        if (DataContext is RightInspectorViewModel vm && !string.IsNullOrWhiteSpace(vm.ActiveTargetPath))
        {
            return vm.ActiveTargetPath;
        }

        return null;
    }

    private string? ResolveTargetParentDirectory(RightInspectorViewModel vm)
    {
        var node = ResolveTargetNode();
        if (node is not null)
        {
            return node.IsDirectory ? node.FullPath : Path.GetDirectoryName(node.FullPath);
        }

        return string.IsNullOrWhiteSpace(vm.ActiveTargetPath) ? null : vm.ActiveTargetPath;
    }

    private void ClearFileTreeSelection()
    {
        if (WorkspaceFileTree.SelectedItem is null)
        {
            return;
        }

        var selectedItem = FindSelectedTreeViewItem(WorkspaceFileTree);
        if (selectedItem is null)
        {
            return;
        }

        var hadFocus = selectedItem.IsKeyboardFocusWithin;
        selectedItem.IsSelected = false;
        if (hadFocus)
        {
            WorkspaceFileTree.Focus();
        }
    }

    private static System.Windows.Controls.TreeViewItem? FindSelectedTreeViewItem(ItemsControl parent)
    {
        for (var i = 0; i < parent.Items.Count; i++)
        {
            if (parent.ItemContainerGenerator.ContainerFromIndex(i) is not System.Windows.Controls.TreeViewItem item)
            {
                continue;
            }

            if (item.IsSelected)
            {
                return item;
            }

            if (item.HasItems)
            {
                var nested = FindSelectedTreeViewItem(item);
                if (nested is not null)
                {
                    return nested;
                }
            }
        }

        return null;
    }

    private string? PromptForName(string title, string placeholder, string parentDir)
    {
        var owner = Window.GetWindow(this);
        var dialog = new FluentWindow
        {
            Title = title,
            Width = 400,
            Height = 185,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = owner is not null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Owner = owner,
            ExtendsContentIntoTitleBar = true,
            WindowBackdropType = WindowBackdropType.None,
            WindowCornerPreference = WindowCornerPreference.Round
        };

        if (Application.Current.TryFindResource("AppSurfaceBrush") is Brush surfaceBrush)
        {
            dialog.Background = surfaceBrush;
        }
        if (Application.Current.TryFindResource("TextPrimaryBrush") is Brush primaryBrush)
        {
            dialog.Foreground = primaryBrush;
        }

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var titleBar = new TitleBar
        {
            Title = title,
            ShowMaximize = false,
            ShowMinimize = false,
            ShowClose = true
        };
        Grid.SetRow(titleBar, 0);
        rootGrid.Children.Add(titleBar);

        var body = new StackPanel { Margin = new Thickness(16, 4, 16, 14) };
        Grid.SetRow(body, 1);

        var pathLabel = new System.Windows.Controls.TextBlock
        {
            Text = parentDir,
            FontSize = 11,
            Opacity = 0.65,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 8),
            ToolTip = parentDir
        };
        body.Children.Add(pathLabel);

        var inputBox = new System.Windows.Controls.TextBox
        {
            FontSize = 12.5,
            Margin = new Thickness(0, 0, 0, 12),
            ToolTip = placeholder
        };
        body.Children.Add(inputBox);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var cancelBtn = new Wpf.Ui.Controls.Button
        {
            Content = "취소",
            Appearance = ControlAppearance.Secondary,
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        var okBtn = new Wpf.Ui.Controls.Button
        {
            Content = "생성",
            Appearance = ControlAppearance.Primary,
            IsDefault = true
        };

        string? result = null;
        okBtn.Click += (_, _) =>
        {
            result = inputBox.Text?.Trim();
            dialog.DialogResult = true;
        };
        cancelBtn.Click += (_, _) => dialog.DialogResult = false;

        actions.Children.Add(cancelBtn);
        actions.Children.Add(okBtn);
        body.Children.Add(actions);
        rootGrid.Children.Add(body);
        dialog.Content = rootGrid;

        dialog.Loaded += (_, _) =>
        {
            dialog.Activate();
            inputBox.Focus();
        };

        if (owner is not null)
        {
            Keyboard.ClearFocus();
            FocusManager.SetFocusedElement(owner, owner);
        }

        return dialog.ShowDialog() == true ? result : null;
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        var current = child;
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = current is Visual or Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return null;
    }

    private void OnHarnessTreeSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (DataContext is not RightInspectorViewModel vm)
        {
            return;
        }

        if (e.NewValue is HarnessTreeNode harnessNode)
        {
            _ = vm.HandleHarnessTreeNodeSelectedAsync(harnessNode);
        }
    }
}
