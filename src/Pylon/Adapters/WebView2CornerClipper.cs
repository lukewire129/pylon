using Microsoft.Web.WebView2.Wpf;

namespace Pylon.Adapters;

/// <summary>
/// Retained as a safe no-op adapter for WebView2 hosts.
/// Applying Win32 <c>SetWindowRgn</c> directly to a WPF WebView2 <c>HwndHost</c> HWND during resize or
/// focus transitions between multiple WebView2 instances can deadlock Chromium's compositor / Win32
/// message pump on Windows. Card rounded borders are rendered by WPF's top-layer border overlay instead.
/// </summary>
public sealed class WebView2CornerClipper : IDisposable
{
    public WebView2CornerClipper(
        WebView2 webView,
        double cornerRadiusDip = 7.0,
        bool roundBottomLeft = true,
        bool roundBottomRight = true)
    {
        _ = webView;
        _ = cornerRadiusDip;
        _ = roundBottomLeft;
        _ = roundBottomRight;
    }

    public void SetRoundedCorners(bool roundBottomLeft, bool roundBottomRight)
    {
        _ = roundBottomLeft;
        _ = roundBottomRight;
    }

    public void Refresh()
    {
    }

    public void Dispose()
    {
    }
}
