using System.Windows;
using AgentIde.Core.ViewModels.Features.Notifications;

namespace AgentIde.App.Windows;

public partial class ApprovalToastWindow : Window
{
    private readonly Window _ownerWindow;

    public ApprovalToastWindow(Window ownerWindow, BotNotificationsViewModel notificationsViewModel)
    {
        InitializeComponent();
        _ownerWindow = ownerWindow;
        Owner = ownerWindow;
        DataContext = notificationsViewModel;

        SizeChanged += (_, _) => Reposition();
        Loaded += (_, _) => Reposition();
    }

    public void Reposition()
    {
        if (!IsVisible || _ownerWindow.WindowState == WindowState.Minimized)
        {
            return;
        }

        OwnedWindowPositioner.AnchorBottomRight(this, _ownerWindow, rightMargin: 12, bottomMargin: 32);
    }
}
