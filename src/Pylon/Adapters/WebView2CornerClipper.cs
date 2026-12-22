using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;

namespace Pylon.Adapters;

/// <summary>
/// Clips a WPF <see cref="WebView2"/> HwndHost child HWND so its bottom corners match the
/// surrounding rounded card border instead of painting sharp 90-degree corners over WPF airspace.
/// </summary>
public sealed class WebView2CornerClipper : IDisposable
{
    private const int RgnAnd = 1;

    private readonly WebView2 _webView;
    private readonly double _cornerRadiusDip;
    private bool _roundBottomLeft;
    private bool _roundBottomRight;
    private bool _disposed;
    private bool _applyScheduled;

    private IntPtr _lastHwnd;
    private int _lastWidth;
    private int _lastHeight;
    private int _lastRadius;
    private bool _lastRoundLeft;
    private bool _lastRoundRight;

    public WebView2CornerClipper(
        WebView2 webView,
        double cornerRadiusDip = 7.0,
        bool roundBottomLeft = true,
        bool roundBottomRight = true)
    {
        _webView = webView;
        _cornerRadiusDip = Math.Max(0, cornerRadiusDip);
        _roundBottomLeft = roundBottomLeft;
        _roundBottomRight = roundBottomRight;

        _webView.Loaded += OnHostEvent;
        _webView.SizeChanged += OnSizeChanged;
        _webView.IsVisibleChanged += OnIsVisibleChanged;
        _webView.DpiChanged += OnDpiChanged;
        _webView.CoreWebView2InitializationCompleted += OnHostEvent;
    }

    public void SetRoundedCorners(bool roundBottomLeft, bool roundBottomRight)
    {
        if (_disposed)
        {
            return;
        }

        if (_roundBottomLeft == roundBottomLeft && _roundBottomRight == roundBottomRight)
        {
            return;
        }

        _roundBottomLeft = roundBottomLeft;
        _roundBottomRight = roundBottomRight;
        ScheduleApply();
    }

    public void Refresh()
    {
        if (!_disposed)
        {
            ScheduleApply();
        }
    }

    private void OnHostEvent(object? sender, EventArgs e) => ScheduleApply();

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyNow();
        ScheduleApply();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_webView.IsVisible)
        {
            ScheduleApply();
        }
    }

    private void OnDpiChanged(object sender, DpiChangedEventArgs e) => ScheduleApply();

    private void ScheduleApply()
    {
        if (_disposed || _applyScheduled)
        {
            return;
        }

        _applyScheduled = true;
        _ = _webView.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ApplyNow);
    }

    private void ApplyNow()
    {
        _applyScheduled = false;
        if (_disposed || !_webView.IsLoaded || !_webView.IsVisible)
        {
            return;
        }

        IntPtr hwnd;
        try
        {
            hwnd = _webView.Handle;
        }
        catch
        {
            return;
        }

        if (hwnd == IntPtr.Zero || !GetClientRect(hwnd, out var rect))
        {
            return;
        }

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(_webView);
        var scale = Math.Max(0.5, (dpi.DpiScaleX + dpi.DpiScaleY) * 0.5);
        var radius = (int)Math.Round(_cornerRadiusDip * scale);
        radius = Math.Clamp(radius, 0, Math.Min(width, height) / 2);

        if (hwnd == _lastHwnd &&
            width == _lastWidth &&
            height == _lastHeight &&
            radius == _lastRadius &&
            _roundBottomLeft == _lastRoundLeft &&
            _roundBottomRight == _lastRoundRight)
        {
            return;
        }

        if (radius <= 0 || (!_roundBottomLeft && !_roundBottomRight))
        {
            SetWindowRgn(hwnd, IntPtr.Zero, true);
        }
        else
        {
            var region = CreateBottomRoundedRegion(width, height, radius, _roundBottomLeft, _roundBottomRight);
            if (region == IntPtr.Zero)
            {
                return;
            }

            // Once SetWindowRgn succeeds, the OS owns the region handle; only delete on failure.
            if (SetWindowRgn(hwnd, region, true) == 0)
            {
                DeleteObject(region);
                return;
            }
        }

        _lastHwnd = hwnd;
        _lastWidth = width;
        _lastHeight = height;
        _lastRadius = radius;
        _lastRoundLeft = _roundBottomLeft;
        _lastRoundRight = _roundBottomRight;
    }

    private static IntPtr CreateBottomRoundedRegion(int width, int height, int radius, bool roundLeft, bool roundRight)
    {
        var diameter = radius * 2;
        var left = roundLeft ? 0 : -radius;
        var top = -radius;
        var right = (roundRight ? width : width + radius) + 1;
        var bottom = height + 1;

        var roundRgn = CreateRoundRectRgn(left, top, right, bottom, diameter, diameter);
        if (roundRgn == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var clipRgn = CreateRectRgn(0, 0, width, height);
        if (clipRgn == IntPtr.Zero)
        {
            DeleteObject(roundRgn);
            return IntPtr.Zero;
        }

        var combined = CreateRectRgn(0, 0, 0, 0);
        if (combined == IntPtr.Zero)
        {
            DeleteObject(roundRgn);
            DeleteObject(clipRgn);
            return IntPtr.Zero;
        }

        var result = CombineRgn(combined, roundRgn, clipRgn, RgnAnd);
        DeleteObject(roundRgn);
        DeleteObject(clipRgn);

        if (result == 0)
        {
            DeleteObject(combined);
            return IntPtr.Zero;
        }

        return combined;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _webView.Loaded -= OnHostEvent;
        _webView.SizeChanged -= OnSizeChanged;
        _webView.IsVisibleChanged -= OnIsVisibleChanged;
        _webView.DpiChanged -= OnDpiChanged;
        _webView.CoreWebView2InitializationCompleted -= OnHostEvent;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetClientRect(IntPtr hWnd, out Rect lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateRoundRectRgn(
        int nLeftRect,
        int nTopRect,
        int nRightRect,
        int nBottomRect,
        int nWidthEllipse,
        int nHeightEllipse);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int CombineRgn(IntPtr hrgnDest, IntPtr hrgnSrc1, IntPtr hrgnSrc2, int fnCombineMode);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr hObject);
}
