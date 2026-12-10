using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Grove.Adapters;
using Grove.Core.Core.Domain;
using Grove.Core.Core.Plugins;
using Microsoft.Web.WebView2.Core;
using Wpf.Ui.Controls;

namespace Grove.Windows;

/// <summary>
/// Shows a plugin's card page in its own window. The page is sandboxed: it is served from a virtual host that maps
/// only the plugin folder, it cannot navigate away, and it talks to Grove through three messages only
/// (data in, "open this link" out). Grove API tokens never reach the page.
/// </summary>
public partial class PluginCardWindow : FluentWindow
{
    private const long MaxDataBytes = 5 * 1024 * 1024;

    // Injected before the page's own scripts: window.grove = { onData(cb), open(url), send(msg) }.
    private const string BridgeScript = """
        (function () {
          var listeners = [], last = null;
          window.grove = {
            onData: function (cb) { listeners.push(cb); if (last) { try { cb(last); } catch (e) {} } },
            open: function (url) { window.chrome.webview.postMessage({ type: 'open', url: String(url) }); },
            send: function (msg) { window.chrome.webview.postMessage(msg); }
          };
          window.chrome.webview.addEventListener('message', function (e) {
            var m = e.data;
            if (m && m.type === 'data') { last = m.payload; listeners.forEach(function (cb) { try { cb(last); } catch (x) {} }); }
          });
          window.chrome.webview.postMessage({ type: 'ready' });
        })();
        """;

    private static readonly Dictionary<string, PluginCardWindow> Open = new(StringComparer.Ordinal);

    private readonly PluginCardInfo _info;
    private readonly string _hostName;
    private readonly DispatcherTimer _watchTimer;
    private DateTime _lastWriteUtc;
    private long _lastLength = -1;
    private bool _closed;

    public static void ShowFor(Window? owner, PluginCardInfo info)
    {
        if (Open.TryGetValue(info.PluginId, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized)
            {
                existing.WindowState = WindowState.Normal;
            }

            existing.Activate();
            return;
        }

        var window = new PluginCardWindow(owner, info);
        Open[info.PluginId] = window;
        window.Show();
    }

    private PluginCardWindow(Window? owner, PluginCardInfo info)
    {
        InitializeComponent();
        if (owner is not null && owner.IsVisible)
        {
            Owner = owner;
        }

        _info = info;
        _hostName = $"plugin-{info.PluginId}.grove";
        Title = info.Title;
        CardTitleBar.Title = info.Title;

        _watchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _watchTimer.Tick += (_, _) => PushDataIfChanged();

        Loaded += async (_, _) => await InitializeAsync();
        Closed += OnWindowClosed;
    }

    private async Task InitializeAsync()
    {
        try
        {
            var entry = _info.Entry.Replace('\\', '/').TrimStart('/');
            if (!File.Exists(Path.Combine(_info.PluginDirectory, entry.Replace('/', Path.DirectorySeparatorChar))))
            {
                ShowError($"카드 페이지를 찾을 수 없습니다: {entry}");
                return;
            }

            await App.WebViewEnvironment.InitializeWebViewAsync(CardWebView);
            if (_closed || CardWebView.CoreWebView2 is not { } core)
            {
                return;
            }

            core.SetVirtualHostNameToFolderMapping(_hostName, _info.PluginDirectory, CoreWebView2HostResourceAccessKind.DenyCors);
            await core.AddScriptToExecuteOnDocumentCreatedAsync(BridgeScript);
            core.NavigationStarting += OnNavigationStarting;
            core.NewWindowRequested += OnNewWindowRequested;
            core.WebMessageReceived += OnWebMessageReceived;

            var theme = App.ThemeService?.CurrentTheme == AppThemeMode.Light ? "light" : "dark";
            core.Navigate($"https://{_hostName}/{entry}?theme={theme}");
            _watchTimer.Start();
        }
        catch (Exception ex)
        {
            ShowError($"카드를 불러올 수 없습니다: {ex.Message}");
        }
    }

    // The page may only ever show its own files; links go to the system browser.
    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Host, _hostName, StringComparison.OrdinalIgnoreCase))
        {
            e.Cancel = true;
            OpenExternal(e.Uri);
        }
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        OpenExternal(e.Uri);
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type))
            {
                return;
            }

            switch (type.GetString())
            {
                case "ready":
                    PushData();
                    break;
                case "open" when root.TryGetProperty("url", out var url):
                    OpenExternal(url.GetString());
                    break;
            }
        }
        catch
        {
            // Malformed message from the page: ignore.
        }
    }

    private static void OpenExternal(string? url)
    {
        // Only web links; never a file path or another scheme coming from page content.
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            LinkLauncher.Open(uri.AbsoluteUri, null);
        }
    }

    private void PushDataIfChanged()
    {
        try
        {
            var info = new FileInfo(_info.ItemsFilePath);
            if (info.Exists && (info.LastWriteTimeUtc != _lastWriteUtc || info.Length != _lastLength))
            {
                PushData();
            }
        }
        catch
        {
            // File mid-write or locked: try again on the next tick.
        }
    }

    private void PushData()
    {
        if (_closed || CardWebView.CoreWebView2 is not { } core)
        {
            return;
        }

        try
        {
            var info = new FileInfo(_info.ItemsFilePath);
            if (!info.Exists || info.Length > MaxDataBytes)
            {
                return;
            }

            var payload = JsonNode.Parse(File.ReadAllText(info.FullName));
            _lastWriteUtc = info.LastWriteTimeUtc;
            _lastLength = info.Length;
            core.PostWebMessageAsJson(new JsonObject { ["type"] = "data", ["payload"] = payload }.ToJsonString());
        }
        catch
        {
            // Unreadable or half-written JSON: keep showing the previous data.
        }
    }

    private void ShowError(string message)
    {
        CardWebView.Visibility = Visibility.Collapsed;
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            // Esc belongs to the page (e.g. clearing a search box); only close when focus is not inside it.
            if (!CardWebView.IsKeyboardFocusWithin)
            {
                e.Handled = true;
                Close();
            }
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _watchTimer.Stop();
        Open.Remove(_info.PluginId);
        CardWebView.Dispose();
    }
}
