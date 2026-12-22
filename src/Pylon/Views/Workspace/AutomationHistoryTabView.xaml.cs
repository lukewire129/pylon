using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Pylon.Core.ViewModels.Features.Workspace;

namespace Pylon.Views.Workspace;

public partial class AutomationHistoryTabView : UserControl
{
    public AutomationHistoryTabView()
    {
        InitializeComponent();
    }

    private void OnDeferClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor || DataContext is not AutomationHistoryTabViewModel vm || !vm.CanDefer)
        {
            return;
        }

        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        void AddOption(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        AddOption("오늘 건너뛰기 (내일부터)", () => vm.DeferToday());
        AddOption("이번 회차만 건너뛰기", () => vm.SkipNext());
        menu.Items.Add(new Separator());
        AddOption("1시간 뒤로 미루기", () => vm.Snooze(TimeSpan.FromHours(1)));
        AddOption("3시간 뒤로 미루기", () => vm.Snooze(TimeSpan.FromHours(3)));
        menu.Items.Add(new Separator());
        AddOption("3일 미루기", () => vm.DeferDays(3));
        AddOption("1주일 미루기", () => vm.DeferDays(7));

        var pullEarlierTarget = vm.PreviewPullEarlier();
        if (pullEarlierTarget is not null || vm.IsDeferred)
        {
            menu.Items.Add(new Separator());
            if (pullEarlierTarget is { } earlier)
            {
                AddOption(
                    $"한 회차 앞당기기 ({earlier.ToLocalTime().ToString("M/d HH:mm", CultureInfo.InvariantCulture)})",
                    () => vm.PullEarlier());
            }

            if (vm.IsDeferred)
            {
                AddOption("미루기 해제 (원래 일정대로)", vm.ClearDeferral);
            }
        }

        menu.IsOpen = true;
    }

    private void OnMigrateClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor || DataContext is not AutomationHistoryTabViewModel vm || !vm.CanMigrate)
        {
            return;
        }

        var targets = vm.GetMigrationTargets();
        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        if (targets.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "이관할 다른 고정 낙서장이 없습니다", IsEnabled = false });
        }
        else
        {
            var owner = Window.GetWindow(this);
            foreach (var target in targets)
            {
                var dest = target;
                var item = new MenuItem { Header = $"'{dest.Name}'(으)로 이관…" };
                item.Click += (_, _) =>
                {
                    if (owner is not null &&
                        MessageBox.Show(
                            owner,
                            $"자동화 '{vm.AutomationName}'과(와) 실행 이력을 '{dest.Name}' 낙서장으로 이관할까요?",
                            "자동화 이관",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Question,
                            MessageBoxResult.No) != MessageBoxResult.Yes)
                    {
                        return;
                    }

                    if (vm.MigrateTo(dest) is { } error && owner is not null)
                    {
                        MessageBox.Show(owner, error, "자동화 이관", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                };
                menu.Items.Add(item);
            }
        }

        menu.IsOpen = true;
    }
}
