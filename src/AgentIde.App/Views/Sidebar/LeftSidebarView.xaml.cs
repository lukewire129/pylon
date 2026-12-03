using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using AgentIde.Core.Core.Domain;
using AgentIde.Core.ViewModels.Features.Sidebar;

namespace AgentIde.App.Views.Sidebar;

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
    public LeftSidebarView()
    {
        InitializeComponent();
    }

    private void OnLaunchBotInWorktreeMenuItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem parentMenuItem ||
            e.OriginalSource is not FrameworkElement { DataContext: BotModel bot } ||
            parentMenuItem.Tag is not FrameworkElement { DataContext: WorktreeModel worktree } ||
            DataContext is not LeftSidebarViewModel vm)
        {
            return;
        }

        var request = new WorktreeBotLaunchRequest(worktree, bot);
        if (vm.LaunchBotInWorktreeCommand.CanExecute(request))
        {
            vm.LaunchBotInWorktreeCommand.Execute(request);
            e.Handled = true;
        }
    }
}
