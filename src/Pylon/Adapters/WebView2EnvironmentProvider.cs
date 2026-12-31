using System.Drawing;
using System.IO;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Pylon.Adapters;

public sealed class WebView2EnvironmentProvider
{
    public static readonly Color AppCanvasBackgroundColor = Color.FromArgb(255, 17, 20, 26);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _browserGate = new(1, 1);
    private CoreWebView2Environment? _environment;
    private CoreWebView2Environment? _browserEnvironment;

    public async Task<CoreWebView2Environment> GetEnvironmentAsync()
    {
        if (_environment is not null)
        {
            return _environment;
        }

        await _gate.WaitAsync();
        try
        {
            if (_environment is null)
            {
                var userDataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Pylon",
                    "WebView2");
                Directory.CreateDirectory(userDataFolder);

                var options = new CoreWebView2EnvironmentOptions
                {
                    AdditionalBrowserArguments = string.Join(" ",
                        "--disable-background-timer-throttling",
                        "--disable-backgrounding-occluded-windows",
                        "--disable-renderer-backgrounding",
                        "--disable-features=msEdgeEfficiencyMode,CalculateNativeWinOcclusion")
                };

                _environment = await CoreWebView2Environment.CreateAsync(
                    browserExecutableFolder: null,
                    userDataFolder: userDataFolder,
                    options: options);
            }

            return _environment;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Separate WebView2 user-data profile for the built-in browser and local HTML/PDF/image viewer,
    /// isolating cookies, storage, and web content from Pylon's internal terminal/chat/plugin views.
    /// </summary>
    public async Task<CoreWebView2Environment> GetBrowserEnvironmentAsync()
    {
        if (_browserEnvironment is not null)
        {
            return _browserEnvironment;
        }

        await _browserGate.WaitAsync();
        try
        {
            if (_browserEnvironment is null)
            {
                var userDataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Pylon",
                    "WebView2Browser");
                Directory.CreateDirectory(userDataFolder);

                var options = new CoreWebView2EnvironmentOptions
                {
                    AdditionalBrowserArguments = string.Join(" ",
                        "--disable-background-timer-throttling",
                        "--disable-backgrounding-occluded-windows",
                        "--disable-renderer-backgrounding",
                        "--disable-features=msEdgeEfficiencyMode,CalculateNativeWinOcclusion")
                };

                _browserEnvironment = await CoreWebView2Environment.CreateAsync(
                    browserExecutableFolder: null,
                    userDataFolder: userDataFolder,
                    options: options);
            }

            return _browserEnvironment;
        }
        finally
        {
            _browserGate.Release();
        }
    }

    public async Task InitializeWebViewAsync(WebView2 webView, Color? backgroundColor = null)
    {
        webView.DefaultBackgroundColor = backgroundColor ?? App.ThemeAdapter?.CurrentCanvasDrawingColor ?? AppCanvasBackgroundColor;
        var env = await GetEnvironmentAsync();
        await webView.EnsureCoreWebView2Async(env);

        var settings = webView.CoreWebView2.Settings;
        settings.AreDefaultContextMenusEnabled = false;
        settings.IsStatusBarEnabled = false;
#if DEBUG
        settings.AreDevToolsEnabled = true;
#else
        settings.AreDevToolsEnabled = false;
#endif
    }

    /// <summary>
    /// Returns true only when <paramref name="uriString"/> stays inside the internal WebView's
    /// assigned virtual host (or <c>about:blank</c> for <c>NavigateToString</c> views).
    /// </summary>
    public static bool IsAllowedInternalNavigation(string? uriString, string? allowedVirtualHost = null)
    {
        if (string.IsNullOrWhiteSpace(uriString) || !Uri.TryCreate(uriString, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(allowedVirtualHost))
        {
            return uri.Scheme is "https" or "http" &&
                   string.Equals(uri.Host, allowedVirtualHost, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(uri.Scheme, "about", StringComparison.OrdinalIgnoreCase) &&
               string.Equals(uri.AbsolutePath, "blank", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Opens http/https links in the system browser; ignores file://, javascript:, etc.</summary>
    public static void OpenExternalWebLink(string? uriString)
    {
        if (Uri.TryCreate(uriString, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            LinkLauncher.Open(uri.AbsoluteUri, null);
        }
    }

    public async Task InitializeBrowserWebViewAsync(WebView2 webView, Color? backgroundColor = null)
    {
        webView.DefaultBackgroundColor = backgroundColor ?? App.ThemeAdapter?.CurrentCanvasDrawingColor ?? AppCanvasBackgroundColor;
        var env = await GetBrowserEnvironmentAsync();
        await webView.EnsureCoreWebView2Async(env);

        var settings = webView.CoreWebView2.Settings;
        settings.AreDefaultContextMenusEnabled = true;
        settings.IsStatusBarEnabled = true;
        settings.AreDevToolsEnabled = true;
        settings.IsWebMessageEnabled = false;
    }

    /// <summary>
    /// Suspends a hidden WebView2 instance so its renderer releases memory and stops burning CPU
    /// while collapsed in a background workspace or panel.
    /// </summary>
    public static async Task TrySuspendWhenHiddenAsync(WebView2 webView, bool skipIfPlayingAudio = false)
    {
        try
        {
            if (webView.CoreWebView2 is not { } core || core.IsSuspended)
            {
                return;
            }

            if (skipIfPlayingAudio && core.IsDocumentPlayingAudio)
            {
                return;
            }

            await core.TrySuspendAsync();
        }
        catch
        {
            // Ignore disposal races or cases where the control became visible again before suspend completed.
        }
    }

    /// <summary>Resumes a suspended WebView2 instance when its host view becomes visible again.</summary>
    public static void ResumeIfSuspended(WebView2 webView)
    {
        try
        {
            if (webView.CoreWebView2 is { IsSuspended: true } core)
            {
                core.Resume();
            }
        }
        catch
        {
            // Ignore shutdown/disposal races.
        }
    }
}
