using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Grove.Core.Core.Domain;
using Grove.Core.ViewModels.Features.Sidebar;

namespace Grove.Views.Sidebar;

public sealed class StringEqualityMultiConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 ||
            values[0] is not string left ||
            values[1] is not string right ||
            string.IsNullOrWhiteSpace(left) ||
            string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

public partial class LeftSidebarView : UserControl
{
    private const string ProjectDragFormat = "Grove.SidebarProject";
    private Point _projectDragStartPoint;
    private ProjectModel? _pendingDragProject;
    private DependencyObject? _dragSourceElement;

    public LeftSidebarView()
    {
        InitializeComponent();
    }

    private void OnProjectPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _projectDragStartPoint = e.GetPosition(this);
        _dragSourceElement = sender as DependencyObject;
        _pendingDragProject = (sender as FrameworkElement)?.DataContext is SidebarProjectGroup spg
            ? spg.Project
            : null;
    }

    private void OnProjectPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _pendingDragProject = null;
        _dragSourceElement = null;
    }

    private void OnProjectPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _pendingDragProject = null;
            _dragSourceElement = null;
            return;
        }

        if (_pendingDragProject is null)
        {
            return;
        }

        var current = e.GetPosition(this);
        if (Math.Abs(current.X - _projectDragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _projectDragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var project = _pendingDragProject;
        var source = _dragSourceElement ?? this;
        _pendingDragProject = null;
        _dragSourceElement = null;

        // Release Button's mouse capture so OLE DragDrop starts cleanly and Click does not fire.
        Mouse.Capture(null);

        var data = new DataObject(ProjectDragFormat, project);
        DragDrop.DoDragDrop(source, data, DragDropEffects.Move);
    }

    private void OnProjectGroupDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(ProjectDragFormat) ||
            sender is not Border border ||
            border.DataContext is not ProjectGroupNodeViewModel groupNode ||
            e.Data.GetData(ProjectDragFormat) is not ProjectModel project)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (string.Equals(project.GroupId, groupNode.Group.Id, StringComparison.OrdinalIgnoreCase))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.Effects = DragDropEffects.Move;
        e.Handled = true;
        border.BorderBrush = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
        border.Background = new SolidColorBrush(Color.FromArgb(0x22, 0x38, 0xBD, 0xF8));
    }

    private void OnProjectGroupDragLeave(object sender, DragEventArgs e)
    {
        if (sender is not Border border)
        {
            return;
        }

        var pos = e.GetPosition(border);
        if (pos.X >= 0 && pos.Y >= 0 && pos.X <= border.ActualWidth && pos.Y <= border.ActualHeight)
        {
            return;
        }

        border.BorderBrush = Brushes.Transparent;
        border.Background = Brushes.Transparent;
    }

    private void OnProjectGroupDrop(object sender, DragEventArgs e)
    {
        if (sender is Border border)
        {
            border.BorderBrush = Brushes.Transparent;
            border.Background = Brushes.Transparent;
        }

        if (!e.Data.GetDataPresent(ProjectDragFormat) ||
            e.Data.GetData(ProjectDragFormat) is not ProjectModel project ||
            sender is not FrameworkElement fe ||
            fe.DataContext is not ProjectGroupNodeViewModel groupNode ||
            DataContext is not LeftSidebarViewModel sidebar)
        {
            return;
        }

        sidebar.MoveProjectToGroup(project, groupNode.Group.Id);
        e.Handled = true;
    }

    private void OnSidebarRootDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(ProjectDragFormat) ||
            e.Data.GetData(ProjectDragFormat) is not ProjectModel project ||
            string.Equals(project.GroupId, DefaultProjectGroupIds.Uncategorized, StringComparison.OrdinalIgnoreCase))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.Effects = DragDropEffects.Move;
        e.Handled = true;
    }

    private void OnSidebarRootDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(ProjectDragFormat) ||
            e.Data.GetData(ProjectDragFormat) is not ProjectModel project ||
            DataContext is not LeftSidebarViewModel sidebar ||
            string.Equals(project.GroupId, DefaultProjectGroupIds.Uncategorized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        sidebar.MoveProjectToGroup(project, DefaultProjectGroupIds.Uncategorized);
        e.Handled = true;
    }

    private void OnGroupRenameKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox tb ||
            tb.DataContext is not ProjectGroupNodeViewModel groupNode ||
            DataContext is not LeftSidebarViewModel sidebar)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            sidebar.CommitRenameGroupCommand.Execute(groupNode);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            groupNode.CancelRenameCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnGroupRenameLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb &&
            tb.DataContext is ProjectGroupNodeViewModel groupNode &&
            groupNode.IsRenaming &&
            DataContext is LeftSidebarViewModel sidebar)
        {
            sidebar.CommitRenameGroupCommand.Execute(groupNode);
        }
    }

    private void OnWorktreeButtonContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not Button btn ||
            btn.ContextMenu is not { } menu ||
            btn.DataContext is not WorktreeModel worktree ||
            DataContext is not LeftSidebarViewModel sidebar)
        {
            return;
        }

        menu.Items.Clear();
        var openChatItem = new MenuItem { Header = "Claude 대화 열기" };
        openChatItem.Click += (_, _) => sidebar.RequestWorktreeAgentChat(worktree);
        menu.Items.Add(openChatItem);
        menu.Items.Add(new Separator());

        var cleanupItem = new MenuItem { Header = "워크트리 정리..." };
        cleanupItem.Click += (_, _) => sidebar.RequestWorktreeCleanup(worktree);
        menu.Items.Add(cleanupItem);
    }

    private void OnProjectButtonContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not Button btn ||
            btn.ContextMenu is not { } menu ||
            btn.DataContext is not SidebarProjectGroup projectGroup ||
            DataContext is not LeftSidebarViewModel sidebar)
        {
            return;
        }

        var project = projectGroup.Project;
        menu.Items.Clear();

        var openChatItem = new MenuItem { Header = "Claude 대화 열기" };
        openChatItem.Click += (_, _) => sidebar.RequestAgentChat(project);
        menu.Items.Add(openChatItem);
        menu.Items.Add(new Separator());

        if (projectGroup.IsGitRepository)
        {
            var addWorktreeItem = new MenuItem { Header = "워크트리 또는 브랜치 생성..." };
            addWorktreeItem.Click += (_, _) => sidebar.OpenAddWorktreeDialogCommand.Execute(project);
            menu.Items.Add(addWorktreeItem);
            menu.Items.Add(new Separator());
        }

        var moveSubMenu = new MenuItem { Header = "그룹으로 이동" };
        foreach (var group in sidebar.AvailableProjectGroups)
        {
            if (string.Equals(group.Id, DefaultProjectGroupIds.Uncategorized, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var isCurrent = string.Equals(project.GroupId, group.Id, StringComparison.OrdinalIgnoreCase);
            var item = new MenuItem
            {
                Header = group.Name,
                IsChecked = isCurrent,
                IsEnabled = !isCurrent
            };
            var targetGroupId = group.Id;
            item.Click += (_, _) => sidebar.MoveProjectToGroup(project, targetGroupId);
            moveSubMenu.Items.Add(item);
        }

        menu.Items.Add(moveSubMenu);

        if (!string.Equals(project.GroupId, DefaultProjectGroupIds.Uncategorized, StringComparison.OrdinalIgnoreCase))
        {
            var removeFromGroupItem = new MenuItem { Header = "그룹에서 빼기" };
            removeFromGroupItem.Click += (_, _) => sidebar.MoveProjectToGroup(project, DefaultProjectGroupIds.Uncategorized);
            menu.Items.Add(removeFromGroupItem);
        }

        menu.Items.Add(new Separator());

        var setupSubMenu = new MenuItem { Header = "워크트리 자동 셋업 명령" };
        var presets = new (string Label, string Command)[]
        {
            ("없음 (설정 파일만 자동 복사)", string.Empty),
            ("pnpm install --prefer-offline", "pnpm install --prefer-offline"),
            ("npm ci", "npm ci"),
            ("npm install", "npm install"),
            ("dotnet restore", "dotnet restore")
        };

        foreach (var (label, cmd) in presets)
        {
            var isSelected = string.Equals(project.SetupCommand?.Trim() ?? string.Empty, cmd, StringComparison.OrdinalIgnoreCase);
            var presetItem = new MenuItem
            {
                Header = label,
                IsChecked = isSelected
            };
            var commandToSet = cmd;
            presetItem.Click += (_, _) => sidebar.SetProjectSetupCommand(project, commandToSet);
            setupSubMenu.Items.Add(presetItem);
        }

        menu.Items.Add(setupSubMenu);
        menu.Items.Add(new Separator());

        var deleteProjectItem = new MenuItem { Header = "목록에서 제거" };
        deleteProjectItem.Click += (_, _) => sidebar.DeleteProjectCommand.Execute(project);
        menu.Items.Add(deleteProjectItem);
    }

    private void OnAddHeaderMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || DataContext is not LeftSidebarViewModel sidebar)
        {
            return;
        }

        if (!sidebar.IsAllScope)
        {
            sidebar.OpenAddProjectDialogCommand.Execute(null);
            return;
        }

        var menu = new ContextMenu
        {
            PlacementTarget = btn,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        var addProjectItem = new MenuItem { Header = "작업공간 폴더 추가" };
        addProjectItem.Click += (_, _) => sidebar.OpenAddProjectDialogCommand.Execute(null);
        menu.Items.Add(addProjectItem);

        var addGroupItem = new MenuItem { Header = "새 작업공간 그룹 추가" };
        addGroupItem.Click += (_, _) => sidebar.OpenAddGroupDialogCommand.Execute(null);
        menu.Items.Add(addGroupItem);

        menu.IsOpen = true;
    }

    private void OnAddProjectToWorkMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || DataContext is not LeftSidebarViewModel sidebar)
        {
            return;
        }

        var menu = new ContextMenu
        {
            PlacementTarget = btn,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        if (sidebar.UnattachedProjectsForWork.Count > 0)
        {
            foreach (var project in sidebar.UnattachedProjectsForWork)
            {
                var target = project;
                var item = new MenuItem
                {
                    Header = $"{project.Name}  ({project.DefaultBranch})"
                };
                item.Click += (_, _) => _ = sidebar.AttachProjectToWorkAsync(target);
                menu.Items.Add(item);
            }

            menu.Items.Add(new Separator());
        }

        var addNewFolderItem = new MenuItem { Header = "+ 새 로컬 폴더 등록..." };
        addNewFolderItem.Click += (_, _) => sidebar.OpenAddProjectDialogCommand.Execute(null);
        menu.Items.Add(addNewFolderItem);

        menu.IsOpen = true;
    }
}
