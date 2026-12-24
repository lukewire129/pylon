using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Pylon.Core.Services;

namespace Pylon;

/// <summary>Tray icon for the login-started background core. Closing the GUI does not close this.</summary>
internal sealed class BackgroundCoreTray : Window, IDisposable
{
    private const int WmTray = 0x8001;
    private const int NimAdd = 0;
    private const int NimDelete = 2;
    private const int NifMessage = 0x1;
    private const int NifIcon = 0x2;
    private const int NifTip = 0x4;
    private readonly ContextMenu _menu;
    private HwndSource? _source;
    private bool _disposed;
    private bool _isClosed;

    public BackgroundCoreTray()
    {
        Title = "Pylon 백그라운드 코어";
        Width = 1;
        Height = 1;
        WindowStyle = WindowStyle.None;
        ShowInTaskbar = false;
        ShowActivated = false;
        Visibility = Visibility.Hidden;
        AllowsTransparency = true;
        Opacity = 0;

        _menu = new ContextMenu();
        _menu.Items.Add(MakeItem("Pylon 열기", OpenDesktop));
        _menu.Items.Add(MakeItem("자동화 상태", () => _ = ShowStatusAsync()));
        _menu.Items.Add(MakeItem("백그라운드 코어 종료", () => _ = QuitAsync()));
        Loaded += OnLoaded;
        Closed += (_, _) =>
        {
            _isClosed = true;
            RemoveIcon();
        };
    }

    private static MenuItem MakeItem(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _source = (HwndSource)PresentationSource.FromVisual(this)!;
        _source.AddHook(WndProc);
        AddIcon(_source.Handle);
        Hide();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmTray && lParam.ToInt32() is 0x202 or 0x205)
        {
            SetForegroundWindow(hwnd);
            _menu.IsOpen = true;
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void AddIcon(IntPtr hwnd)
    {
        var data = new NotifyIconData
        {
            cbSize = Marshal.SizeOf<NotifyIconData>(),
            hWnd = hwnd,
            uID = 1,
            uFlags = NifMessage | NifIcon | NifTip,
            uCallbackMessage = WmTray,
            hIcon = LoadIcon(IntPtr.Zero, new IntPtr(32512)),
            szTip = "Pylon 백그라운드 코어"
        };
        Shell_NotifyIcon(NimAdd, ref data);
    }

    private void RemoveIcon()
    {
        if (_source is null)
        {
            return;
        }

        var data = new NotifyIconData
        {
            cbSize = Marshal.SizeOf<NotifyIconData>(),
            hWnd = _source.Handle,
            uID = 1
        };
        Shell_NotifyIcon(NimDelete, ref data);
    }

    private static void OpenDesktop()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe))
            {
                return;
            }

            Process.Start(new ProcessStartInfo { FileName = exe, UseShellExecute = true });
        }
        catch
        {
            // Opening the GUI is best-effort from the tray.
        }
    }

    private static async Task ShowStatusAsync()
    {
        var snapshot = await PylonTerminalDaemonClient.GetAutomationStatusAsync();
        MessageBox.Show(
            $"실행 중: {snapshot?.RunningCount ?? 0}\n승인 대기: {snapshot?.PendingApprovalCount ?? 0}",
            "Pylon 백그라운드 코어",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private static async Task QuitAsync()
    {
        try { await PylonTerminalDaemonClient.StopDaemonAsync(); } catch { /* still exit */ }
        Application.Current?.Shutdown();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        RemoveIcon();
        if (!_isClosed)
        {
            Close();
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(int dwMessage, ref NotifyIconData lpData);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
