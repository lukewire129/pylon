using System.Drawing;
using System.IO;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace AgentIde.App.Adapters;

public sealed class WebView2EnvironmentProvider
{
    public static readonly Color AppCanvasBackgroundColor = Color.FromArgb(255, 17, 20, 26);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private CoreWebView2Environment? _environment;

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
                    "AgentIde",
                    "WebView2");
                Directory.CreateDirectory(userDataFolder);

                _environment = await CoreWebView2Environment.CreateAsync(
                    browserExecutableFolder: null,
                    userDataFolder: userDataFolder);
            }

            return _environment;
        }
        finally
        {
            _gate.Release();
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
        settings.AreDevToolsEnabled = true;
    }
}
