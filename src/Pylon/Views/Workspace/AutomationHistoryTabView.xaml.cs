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
}
