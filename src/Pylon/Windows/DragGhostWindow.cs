using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace Pylon.Windows;

/// <summary>
/// Click-through floating 6:4 miniature screen capture of the dragged card that follows
/// the bottom-right of the cursor during tile/file drag operations.
/// </summary>
internal sealed class DragGhostWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int Srccopy = 0x00CC0020;

    // Fixed 6:4 ratio (240 x 160)
    private const double GhostWidth = 240.0;
    private const double GhostHeight = 160.0;

    public DragGhostWindow(string title, string subtitle, FrameworkElement? sourceElement = null)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        IsHitTestVisible = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Opacity = 0.92;

        var surfaceBrush = TryFindBrush("AppSurfaceBrush", Color.FromRgb(24, 24, 28));
        var canvasBrush = TryFindBrush("AppCanvasBrush", Color.FromRgb(14, 14, 18));
        var accentBrush = TryFindBrush("AccentPrimaryBrush", Color.FromRgb(59, 130, 246));
        var textPrimary = TryFindBrush("TextPrimaryBrush", Colors.White);
        var textMuted = TryFindBrush("TextMutedBrush", Color.FromRgb(161, 161, 170));

        var captured = TryCaptureScreenBitmap(sourceElement);
        UIElement innerContent;
        if (captured is not null)
        {
            innerContent = new Border
            {
                Width = GhostWidth,
                Height = GhostHeight,
                CornerRadius = new CornerRadius(7),
                ClipToBounds = true,
                Background = canvasBrush,
                Child = new Image
                {
                    Source = captured,
                    Stretch = Stretch.UniformToFill,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Top
                }
            };
        }
        else
        {
            innerContent = new Border
            {
                Width = GhostWidth,
                Height = GhostHeight,
                CornerRadius = new CornerRadius(7),
                Background = surfaceBrush,
                Padding = new Thickness(12, 10, 12, 10),
                Child = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = title,
                            FontSize = 12,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = textPrimary,
                            TextTrimming = TextTrimming.CharacterEllipsis
                        },
                        new TextBlock
                        {
                            Text = subtitle,
                            FontSize = 10.5,
                            Foreground = textMuted,
                            Margin = new Thickness(0, 4, 0, 0),
                            TextTrimming = TextTrimming.CharacterEllipsis
                        }
                    }
                }
            };
        }

        Content = new Border
        {
            Margin = new Thickness(10),
            CornerRadius = new CornerRadius(8),
            BorderBrush = accentBrush,
            BorderThickness = new Thickness(1.5),
            Background = canvasBrush,
            Effect = new DropShadowEffect
            {
                BlurRadius = 20,
                ShadowDepth = 4,
                Opacity = 0.5,
                Color = Colors.Black
            },
            Child = innerContent
        };

        SourceInitialized += OnSourceInitialized;
        UpdatePositionFromCursor();
    }

    public void UpdatePositionFromCursor()
    {
        if (!GetCursorPos(out var pt))
        {
            return;
        }

        var (dpiScaleX, dpiScaleY) = GetDpiInverseScale(this);
        Left = pt.X * dpiScaleX + 14;
        Top = pt.Y * dpiScaleY + 14;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        MakeClickThrough(this);
    }

    /// <summary>
    /// Captures the exact on-screen pixels of <paramref name="element"/> via Win32 BitBlt,
    /// including WebView2 HwndHost terminal surfaces.
    /// </summary>
    private static BitmapSource? TryCaptureScreenBitmap(FrameworkElement? element)
    {
        if (element is null || !element.IsLoaded || element.ActualWidth < 20 || element.ActualHeight < 20)
        {
            return null;
        }

        try
        {
            var topLeft = element.PointToScreen(new Point(0, 0));
            var bottomRight = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
            var width = Math.Max(1, (int)Math.Round(bottomRight.X - topLeft.X));
            var height = Math.Max(1, (int)Math.Round(bottomRight.Y - topLeft.Y));

            var screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
            {
                return null;
            }

            var memDc = IntPtr.Zero;
            var hBitmap = IntPtr.Zero;
            var oldObj = IntPtr.Zero;
            try
            {
                memDc = CreateCompatibleDC(screenDc);
                hBitmap = CreateCompatibleBitmap(screenDc, width, height);
                if (memDc == IntPtr.Zero || hBitmap == IntPtr.Zero)
                {
                    return null;
                }

                oldObj = SelectObject(memDc, hBitmap);
                if (!BitBlt(memDc, 0, 0, width, height, screenDc, (int)Math.Round(topLeft.X), (int)Math.Round(topLeft.Y), Srccopy))
                {
                    return null;
                }

                var bmp = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap,
                    IntPtr.Zero,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                bmp.Freeze();
                return bmp;
            }
            finally
            {
                if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldObj);
                if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
                if (memDc != IntPtr.Zero) DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }
        catch
        {
            return null;
        }
    }

    internal static void MakeClickThrough(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var style = GetWindowLong(hwnd, GwlExStyle);
        SetWindowLong(hwnd, GwlExStyle, style | WsExTransparent | WsExToolWindow);
    }

    internal static (double InvScaleX, double InvScaleY) GetDpiInverseScale(Visual visual)
    {
        var source = PresentationSource.FromVisual(visual);
        if (source?.CompositionTarget is not null)
        {
            return (source.CompositionTarget.TransformFromDevice.M11, source.CompositionTarget.TransformFromDevice.M22);
        }

        return (1.0, 1.0);
    }

    internal static Brush TryFindBrush(string key, Color fallback)
    {
        if (Application.Current?.TryFindResource(key) is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(fallback);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    internal static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(
        IntPtr hdcDest,
        int nXDest,
        int nYDest,
        int nWidth,
        int nHeight,
        IntPtr hdcSrc,
        int nXSrc,
        int nYSrc,
        int dwRop);
}

/// <summary>
/// Click-through Topmost translucent blue overlay that renders the exact target drop slot
/// cleanly even above WebView2 HwndHost terminal panes.
/// </summary>
internal sealed class DropZonePreviewWindow : Window
{
    private readonly TextBlock _label;

    public DropZonePreviewWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        IsHitTestVisible = false;
        ResizeMode = ResizeMode.NoResize;

        var accent = DragGhostWindow.TryFindBrush("AccentPrimaryBrush", Color.FromRgb(59, 130, 246));
        var surface = DragGhostWindow.TryFindBrush("AppSurfaceBrush", Color.FromRgb(24, 24, 28));
        var textPrimary = DragGhostWindow.TryFindBrush("TextPrimaryBrush", Colors.White);

        _label = new TextBlock
        {
            Text = string.Empty,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = textPrimary
        };

        Content = new Border
        {
            Margin = new Thickness(4),
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(64, 59, 130, 246)),
            BorderBrush = accent,
            BorderThickness = new Thickness(2),
            Child = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                CornerRadius = new CornerRadius(6),
                Background = surface,
                BorderBrush = accent,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 6, 12, 6),
                Child = _label
            }
        };

        SourceInitialized += (_, _) => DragGhostWindow.MakeClickThrough(this);
    }

    public void ShowAtDipRect(Rect dipRect, string label)
    {
        if (dipRect.Width < 10 || dipRect.Height < 10)
        {
            Hide();
            return;
        }

        _label.Text = label;
        Left = dipRect.Left;
        Top = dipRect.Top;
        Width = dipRect.Width;
        Height = dipRect.Height;
        if (!IsVisible)
        {
            Show();
        }
    }
}
