using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Pylon.Core.Automation;
using Pylon.Core.Domain;
using Pylon.Core.Scratch;
using Pylon.Windows;
using Pylon.Core.ViewModels.Features.Sidebar;

namespace Pylon.Views.Sidebar;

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
    private const string ProjectDragFormat = "Pylon.SidebarProject";
    private Point _projectDragStartPoint;
    private ProjectModel? _pendingDragProject;
    private DependencyObject? _dragSourceElement;

    // Heights of the workspace / agent rows while both are open (the splitter turns them into pixels).
    private GridLength _openWorkspaceHeight = new(1, GridUnitType.Star);
    private GridLength _openAgentHeight = new(1, GridUnitType.Star);
    private bool _bothSectionsWereOpen = true;

    public LeftSidebarView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is LeftSidebarViewModel oldVm)
        {
            oldVm.PropertyChanged -= OnSidebarPropertyChanged;
        }

        if (e.NewValue is LeftSidebarViewModel newVm)
        {
            newVm.PropertyChanged += OnSidebarPropertyChanged;
            ApplySectionRows(newVm);
        }
    }

    private void OnSidebarPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is LeftSidebarViewModel vm &&
            e.PropertyName is nameof(LeftSidebarViewModel.IsWorkspaceExpanded) or nameof(LeftSidebarViewModel.IsAgentActivityExpanded))
        {
            ApplySectionRows(vm);
        }
    }

    /// <summary>
    /// A collapsed section shrinks to its header; the open one takes the freed space. The splitter only
    /// makes sense with both open, and their dragged sizes come back when both are open again.
    /// </summary>
    private void ApplySectionRows(LeftSidebarViewModel vm)
    {
        var workspaceRow = SidebarLayoutGrid.RowDefinitions[3];
        var agentRow = SidebarLayoutGrid.RowDefinitions[5];
        var bothOpen = vm.IsWorkspaceExpanded && vm.IsAgentActivityExpanded;

        if (_bothSectionsWereOpen && !bothOpen)
        {
            _openWorkspaceHeight = workspaceRow.Height;
            _openAgentHeight = agentRow.Height;
        }

        var star = new GridLength(1, GridUnitType.Star);
        workspaceRow.Height = !vm.IsWorkspaceExpanded ? GridLength.Auto : bothOpen ? _openWorkspaceHeight : star;
        workspaceRow.MinHeight = vm.IsWorkspaceExpanded ? 140 : 0;
        agentRow.Height = !vm.IsAgentActivityExpanded ? GridLength.Auto : bothOpen ? _openAgentHeight : star;
        agentRow.MinHeight = vm.IsAgentActivityExpanded ? 120 : 0;
        WorkspaceActivitySplitter.Visibility = bothOpen ? Visibility.Visible : Visibility.Collapsed;
        _bothSectionsWereOpen = bothOpen;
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

        var cleanupItem = new MenuItem { Header = "워크트리 정리..." };
        cleanupItem.Click += (_, _) => sidebar.RequestWorktreeCleanup(worktree);
        menu.Items.Add(cleanupItem);
    }

    private void OnScratchPadContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not Button btn ||
            btn.ContextMenu is not { } menu ||
            btn.DataContext is not ScratchPadItem pad ||
            DataContext is not LeftSidebarViewModel sidebar)
        {
            return;
        }

        var project = pad.Project;
        menu.Items.Clear();
        if (pad.IsPinned)
        {
            var unpinItem = new MenuItem { Header = "고정 해제" };
            unpinItem.Click += (_, _) => sidebar.RequestScratchPinChange(project, null);
            menu.Items.Add(unpinItem);
            AddAutomationItems(menu, project, Window.GetWindow(this));
        }
        else
        {
            var pinItem = new MenuItem { Header = "고정하고 이름 붙이기" };
            pinItem.Click += (_, _) =>
            {
                var name = ScratchNameDialogWindow.Ask(Window.GetWindow(this), project.Name);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    sidebar.RequestScratchPinChange(project, name);
                }
            };
            menu.Items.Add(pinItem);
        }

        menu.Items.Add(new Separator());
        var exportPadItem = new MenuItem { Header = "이 낙서 백업 (ZIP)..." };
        exportPadItem.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "낙서 백업 저장",
                Filter = "ZIP 압축 파일 (*.zip)|*.zip",
                DefaultExt = ".zip",
                FileName = ScratchArchive.BuildBackupFileName(project.Name)
            };
            if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            {
                sidebar.RequestScratchExportPad(project, dialog.FileName);
            }
        };
        menu.Items.Add(exportPadItem);
    }

    private void OnScratchHeaderMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || DataContext is not LeftSidebarViewModel sidebar)
        {
            return;
        }

        var owner = Window.GetWindow(this);
        var menu = new ContextMenu
        {
            PlacementTarget = btn,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        var importZipItem = new MenuItem { Header = "ZIP 파일에서 불러오기..." };
        importZipItem.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "백업된 낙서장 ZIP 파일 선택",
                Filter = "ZIP 백업 파일 (*.zip)|*.zip|모든 파일 (*.*)|*.*",
                Multiselect = false
            };
            if (dialog.ShowDialog(owner) == true)
            {
                sidebar.RequestScratchImportZip(dialog.FileName);
            }
        };
        menu.Items.Add(importZipItem);

        var importFolderItem = new MenuItem { Header = "폴더에서 불러오기..." };
        importFolderItem.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "불러올 낙서 또는 scratch 폴더 선택",
                Multiselect = false
            };
            if (dialog.ShowDialog(owner) == true)
            {
                sidebar.RequestScratchImportFolder(dialog.FolderName);
            }
        };
        menu.Items.Add(importFolderItem);

        menu.Items.Add(new Separator());

        var exportAllItem = new MenuItem
        {
            Header = "전체 낙서장 백업 (ZIP)...",
            IsEnabled = sidebar.ScratchPads.Count > 0
        };
        exportAllItem.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "낙서장 전체 백업 저장",
                Filter = "ZIP 압축 파일 (*.zip)|*.zip",
                DefaultExt = ".zip",
                FileName = ScratchArchive.BuildBackupFileName()
            };
            if (dialog.ShowDialog(owner) == true)
            {
                sidebar.RequestScratchExportAll(dialog.FileName);
            }
        };
        menu.Items.Add(exportAllItem);

        menu.Items.Add(new Separator());

        var openFolderItem = new MenuItem { Header = "낙서장 폴더 열기" };
        openFolderItem.Click += (_, _) => sidebar.RequestScratchOpenRootFolder();
        menu.Items.Add(openFolderItem);

        var refreshItem = new MenuItem { Header = "목록 새로고침" };
        refreshItem.Click += (_, _) => sidebar.RequestScratchRefresh();
        menu.Items.Add(refreshItem);

        menu.IsOpen = true;
    }

    // A pinned pad is a bot: its automations (files in its automations folder) are listed here.
    private static void AddAutomationItems(ContextMenu menu, ProjectModel bot, Window? owner)
    {
        if (App.Automations is not { } automations)
        {
            return;
        }

        IReadOnlyList<AutomationInfo> list;
        try
        {
            list = automations.List(bot.RootPath);
        }
        catch
        {
            return; // the menu must open even when the folder cannot be read
        }

        menu.Items.Add(new Separator());
        var root = new MenuItem { Header = list.Count == 0 ? "자동화" : $"자동화 ({list.Count})" };
        var create = new MenuItem { Header = "새 자동화…" };
        create.Click += (_, _) => AutomationEditorDialogWindow.Show(owner, automations, bot);
        root.Items.Add(create);
        root.Items.Add(new Separator());
        if (list.Count == 0)
        {
            root.Items.Add(new MenuItem { Header = "아직 없습니다. 봇에게 \"매일 9시에 …해 줘\"라고 말해도 됩니다.", IsEnabled = false });
        }

        foreach (var info in list)
        {
            var definition = info.Definition;
            var item = new MenuItem { Header = $"{definition.Name} · {info.StatusText}" };
            if (!definition.IsValid)
            {
                item.IsEnabled = false;
                root.Items.Add(item);
                continue;
            }

            item.Items.Add(new MenuItem { Header = $"{definition.Schedule.Describe()} · {definition.PermissionText}", IsEnabled = false });
            item.Items.Add(new MenuItem { Header = definition.PlaceText, IsEnabled = false });

            var runNow = new MenuItem { Header = "지금 실행", IsEnabled = !info.IsRunning };
            runNow.Click += (_, _) => _ = Task.Run(() => automations.RunNowAsync(bot, definition.Name));
            item.Items.Add(runNow);

            if (info.IsApproved)
            {
                var off = new MenuItem { Header = "끄기" };
                off.Click += (_, _) => automations.Disable(definition);
                item.Items.Add(off);
            }
            else
            {
                var on = new MenuItem { Header = "켜기…" };
                on.Click += (_, _) => automations.RequestApproval(bot, definition);
                item.Items.Add(on);
            }

            if (info.LastRunFile is { } runFile)
            {
                var when = info.LastRunAt?.ToLocalTime().ToString("M/d HH:mm", CultureInfo.InvariantCulture);
                var last = new MenuItem { Header = $"최근 결과 열기 ({info.LastResult} · {when})" };
                last.Click += (_, _) => OpenWithShell(runFile);
                item.Items.Add(last);
            }

            item.Items.Add(new Separator());
            var edit = new MenuItem { Header = "편집…" };
            edit.Click += (_, _) => AutomationEditorDialogWindow.Show(owner, automations, bot, info);
            item.Items.Add(edit);

            var delete = new MenuItem { Header = "삭제…" };
            delete.Click += (_, _) =>
            {
                if (owner is null ||
                    MessageBox.Show(owner, $"자동화 '{definition.Name}'을(를) 지울까요? 지난 실행 기록은 남습니다.", "자동화 삭제",
                        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                {
                    return;
                }

                if (automations.Delete(definition) is { } error)
                {
                    MessageBox.Show(owner, error, "자동화 삭제", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            };
            item.Items.Add(delete);

            root.Items.Add(item);
        }

        root.Items.Add(new Separator());
        var openFolder = new MenuItem { Header = "자동화 폴더 열기" };
        openFolder.Click += (_, _) =>
        {
            try
            {
                OpenWithShell(Directory.CreateDirectory(AutomationFiles.FolderOf(bot.RootPath)).FullName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Nothing to open.
            }
        };
        root.Items.Add(openFolder);
        menu.Items.Add(root);
    }

    private static void OpenWithShell(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch
        {
            // No program for it, or the file is gone.
        }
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
