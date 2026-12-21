using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Pylon.Adapters;
using Pylon.Core.Domain;
using Pylon.Core.Plugins;
using Pylon.Core.Plugins.AgentStart;
using Pylon.Core.Plugins.AttentionQueue;
using Pylon.Core.Plugins.PrTraffic;
using Pylon.Core.Plugins.SessionJournal;
using Pylon.Core.Plugins.InstructionHealth;
using Pylon.Core.Plugins.UsageLedger;
using Pylon.Core.Plugins.SafetyScan;
using Pylon.Core.Plugins.WorktreeHygiene;
using Pylon.Windows;
using Microsoft.Web.WebView2.Core;

namespace Pylon.Views.Plugins;

/// <summary>
/// Shows a plugin's card page, in its own window or in the fixed panel (see <see cref="PluginCardPlaces"/>). The page is sandboxed: it is served from a virtual host that maps
/// only the plugin folder, it cannot navigate away, and it talks to Pylon through a few messages
/// (data in, open a link, start an agent, open a briefing row, propose a worktree cleanup, open a waiting row,
/// open a pull request, propose an instruction-file fix). Pylon API tokens never reach the page. A cleanup, queue,
/// pull-request or fix message carries only an item id.
/// </summary>
public partial class PluginCardView : UserControl
{
    // Injected before the page's own scripts: window.pylon = { onData(cb), open(url), send(msg) }.
    private const string BridgeScript = """
        (function () {
          var listeners = [], messageListeners = [], last = null;
          window.pylon = {
            onData: function (cb) { listeners.push(cb); if (last) { try { cb(last); } catch (e) {} } },
            onMessage: function (cb) { messageListeners.push(cb); },
            open: function (url) { window.chrome.webview.postMessage({ type: 'open', url: String(url) }); },
            send: function (msg) { window.chrome.webview.postMessage(msg); }
          };
          window.chrome.webview.addEventListener('message', function (e) {
            var m = e.data;
            if (m && m.type === 'data') { last = m.payload; listeners.forEach(function (cb) { try { cb(last); } catch (x) {} }); }
            else if (m) { messageListeners.forEach(function (cb) { try { cb(m); } catch (x) {} }); }
          });
          window.addEventListener('keydown', function (e) {
            if (e.key === 'F5' || ((e.ctrlKey || e.metaKey) && (e.key === 'r' || e.key === 'R'))) {
              e.preventDefault();
              window.chrome.webview.postMessage({ type: 'reload' });
            }
          });
          window.chrome.webview.postMessage({ type: 'ready' });
        })();
        """;

    private readonly PluginCardInfo _info;
    private readonly string _hostName;
    private readonly DispatcherTimer _watchTimer;
    private DateTime _lastWriteUtc;
    private long _lastLength = -1;
    private bool _hasPostedData;
    private bool _closed;
    private bool _initializeStarted;
    private bool _isInitialized;
    private bool _pendingThemeReload;
    private string? _pendingFocusItemId;

    // PR traffic card only. The write time of the last items.json posted to the page, and of the last one
    // that was on screen. They differ while a card in the fixed panel is hidden: its page still gets new lists.
    private DateTime? _prTrafficPostedUtc;
    private DateTime? _prTrafficShownUtc;

    private bool IsPrTrafficCard => string.Equals(_info.PluginId, PrTrafficPaths.PluginId, StringComparison.Ordinal);

    public PluginCardView(PluginCardInfo info, string? focusItemId = null)
    {
        InitializeComponent();
        _info = info;
        _pendingFocusItemId = string.IsNullOrWhiteSpace(focusItemId) ? null : focusItemId;
        _hostName = $"plugin-{info.PluginId}.pylon";

        _watchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _watchTimer.Tick += (_, _) => PushDataIfChanged();

        // WebView2 needs a shown host to start, and the fixed panel can hold cards nobody has looked at yet.
        Loaded += (_, _) => InitializeWhenShown();
        IsVisibleChanged += (_, _) => OnVisibilityChanged();
        if (App.ThemeService is { } theme)
        {
            theme.ThemeChanged += OnThemeChanged;
        }
    }

    /// <summary>True while the keyboard is inside the page, where Esc belongs to the page.</summary>
    public bool IsPageFocused => CardWebView.IsKeyboardFocusWithin;

    /// <summary>The user asked for a card that is already open.</summary>
    public void ShowAgain(string? focusItemId)
    {
        if (string.Equals(_info.PluginId, SafetyScanPaths.PluginId, StringComparison.Ordinal))
        {
            SafetyScanNavigation.RequestRefresh();
        }

        if (!string.IsNullOrWhiteSpace(focusItemId))
        {
            FocusItem(focusItemId);
        }
    }

    /// <summary>F5 / Ctrl+R pressed outside the page (the page forwards its own).</summary>
    public bool TryHandleReloadKey(KeyEventArgs e)
    {
        if (e.Key != Key.F5 && (e.Key != Key.R || (Keyboard.Modifiers & ModifierKeys.Control) == 0))
        {
            return false;
        }

        e.Handled = true;
        ReloadCard();
        return true;
    }

    /// <summary>Ends the card for good. Moving it to another place opens a new view.</summary>
    public void CloseCard()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        _watchTimer.Stop();
        AcknowledgePrTrafficShown();
        if (App.ThemeService is { } theme)
        {
            theme.ThemeChanged -= OnThemeChanged;
        }

        try
        {
            if (CardWebView.CoreWebView2 is { } core)
            {
                core.NavigationStarting -= OnNavigationStarting;
                core.NewWindowRequested -= OnNewWindowRequested;
                core.WebMessageReceived -= OnWebMessageReceived;
            }

            CardWebView.Dispose();
        }
        catch
        {
            // Ignore shutdown disposal races.
        }
    }

    private void InitializeWhenShown()
    {
        if (_initializeStarted || _closed || !IsLoaded || !IsVisible)
        {
            return;
        }

        _initializeStarted = true;
        _ = InitializeAsync();
    }

    private void OnVisibilityChanged()
    {
        InitializeWhenShown();
        OnPrTrafficVisibilityChanged();

        if (_closed || !_isInitialized || CardWebView.CoreWebView2 is not { } core)
        {
            return;
        }

        if (IsVisible)
        {
            WebView2EnvironmentProvider.ResumeIfSuspended(CardWebView);
            _watchTimer.Start();
            if (_pendingThemeReload)
            {
                _pendingThemeReload = false;
                _hasPostedData = false;
                _lastLength = -1;
                core.Navigate(CardAddress());
            }
            else
            {
                PushDataIfChanged();
            }
        }
        else
        {
            _watchTimer.Stop();
            ScheduleSuspendIfHidden();
        }
    }

    private void ScheduleSuspendIfHidden()
    {
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, async () =>
        {
            if (!_closed && !IsVisible && _isInitialized)
            {
                await WebView2EnvironmentProvider.TrySuspendWhenHiddenAsync(CardWebView);
            }
        });
    }

    /// <summary>
    /// A card in the fixed panel is put away without being closed: another card is picked, the right column
    /// goes back to the inspector, or the column is hidden. That is this card's "the window was closed".
    /// When it comes back, the list its page already holds is on screen again.
    /// </summary>
    private void OnPrTrafficVisibilityChanged()
    {
        if (!IsPrTrafficCard || _closed)
        {
            return;
        }

        if (IsVisible)
        {
            _prTrafficShownUtc = _prTrafficPostedUtc;
        }
        else
        {
            AcknowledgePrTrafficShown();
        }
    }

    /// <summary>
    /// This view stops showing its rows (closed, or hidden in the fixed panel). The core clears "newly red"
    /// for the rows it had published before the last list shown here was written. The page is not asked, and
    /// a row that turned red after that list (or while the card was hidden) keeps its mark.
    /// </summary>
    private void AcknowledgePrTrafficShown()
    {
        if (_prTrafficShownUtc is not { } shownUtc)
        {
            return;
        }

        _prTrafficShownUtc = null;
        var shownUpTo = new DateTimeOffset(DateTime.SpecifyKind(shownUtc, DateTimeKind.Utc));
        // A small file write behind a lock: keep it off the UI thread.
        _ = Task.Run(() => PrTrafficNavigation.AcknowledgeShown(shownUpTo));
    }

    /// <summary>
    /// The user opened this row or started an agent from it, so the core stops calling it "newly red".
    /// Only the id goes to the core. It rewrites its own summary, and the card follows through items.json.
    /// </summary>
    private static void AcknowledgePrTraffic(string? itemId)
    {
        _ = Task.Run(() => PrTrafficNavigation.Acknowledge(itemId));
    }

    // The page reads the theme from its address, so a card that stays open in the panel is opened again.
    private void OnThemeChanged(object? sender, AppThemeMode mode)
    {
        if (_closed || !_isInitialized || CardWebView.CoreWebView2 is not { } core)
        {
            return;
        }

        if (!IsVisible)
        {
            _pendingThemeReload = true;
            return;
        }

        _hasPostedData = false;
        _lastLength = -1;
        core.Navigate(CardAddress());
    }

    private string CardAddress()
    {
        var entry = _info.Entry.Replace('\\', '/').TrimStart('/');
        var theme = App.ThemeService?.CurrentTheme == AppThemeMode.Light ? "light" : "dark";
        return $"https://{_hostName}/{entry}?theme={theme}";
    }

    private void ReloadCard()
    {
        if (_closed || CardWebView.CoreWebView2 is not { } core)
        {
            return;
        }

        _hasPostedData = false;
        _lastLength = -1;
        if (string.Equals(_info.PluginId, PrTrafficPaths.PluginId, StringComparison.Ordinal))
        {
            PrTrafficNavigation.RequestRefresh();
        }

        core.Reload();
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
            if (_closed)
            {
                return;
            }

            core.NavigationStarting += OnNavigationStarting;
            core.NewWindowRequested += OnNewWindowRequested;
            core.WebMessageReceived += OnWebMessageReceived;
            if (string.Equals(_info.PluginId, WorktreeHygienePaths.PluginId, StringComparison.Ordinal))
            {
                WorktreeHygieneNavigation.RequestRefresh();
            }
            else if (string.Equals(_info.PluginId, AttentionQueuePaths.PluginId, StringComparison.Ordinal))
            {
                AttentionQueueNavigation.RequestRefresh();
            }

            if (string.Equals(_info.PluginId, UsageLedgerPaths.PluginId, StringComparison.Ordinal))
            {
                UsageLedgerNavigation.RequestRefresh();
            }

            if (string.Equals(_info.PluginId, PrTrafficPaths.PluginId, StringComparison.Ordinal))
            {
                PrTrafficNavigation.RequestRefresh();
            }

            if (string.Equals(_info.PluginId, InstructionHealthPaths.PluginId, StringComparison.Ordinal))
            {
                InstructionHealthNavigation.RequestRefresh();
            }

            if (string.Equals(_info.PluginId, SafetyScanPaths.PluginId, StringComparison.Ordinal))
            {
                SafetyScanNavigation.RequestRefresh();
            }

            core.Navigate(CardAddress());
            _isInitialized = true;
            if (IsVisible)
            {
                _watchTimer.Start();
            }
            else
            {
                ScheduleSuspendIfHidden();
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                ShowError($"카드를 불러올 수 없습니다: {ex.Message}");
            }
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
                case "reload":
                    ReloadCard();
                    break;
                case "open" when root.TryGetProperty("url", out var url):
                    OpenExternal(url.GetString());
                    break;
                case "open-place" when string.Equals(_info.PluginId, SessionJournalPaths.PluginId, StringComparison.Ordinal)
                    && root.TryGetProperty("id", out var placeId):
                    OpenJournalPlace(placeId.GetString());
                    break;
                case "config-get":
                    PostManagedConfig();
                    break;
                case "config-save" when root.TryGetProperty("key", out var cfgKey) && root.TryGetProperty("value", out var cfgValue):
                    _ = SaveManagedConfigAsync(cfgKey.GetString(), cfgValue.GetRawText());
                    break;
                case "discover":
                    _ = DiscoverForPageAsync(root);
                    break;
                case "start-agent" when root.TryGetProperty("id", out var idEl):
                    // Only the item id is taken from the page. repo-watch re-reads items.json.
                    // The traffic card re-reads the summary the core wrote, then asks before starting.
                    if (string.Equals(_info.PluginId, PrTrafficPaths.PluginId, StringComparison.Ordinal))
                    {
                        _ = StartPrTrafficAsync(idEl.GetString());
                    }
                    else
                    {
                        _ = StartAgentAsync(idEl.GetString());
                    }

                    break;
                case "open-pr" when string.Equals(_info.PluginId, PrTrafficPaths.PluginId, StringComparison.Ordinal)
                    && root.TryGetProperty("id", out var openPrId):
                    OpenPrTraffic(openPrId.GetString());
                    break;
                case "remove-worktree" when string.Equals(_info.PluginId, WorktreeHygienePaths.PluginId, StringComparison.Ordinal)
                    && root.TryGetProperty("id", out var removeId):
                    // Only the id is taken from the page. The core reads git again and asks before deleting.
                    _ = RemoveWorktreeAsync(removeId.GetString());
                    break;
                case "open-worktree" when string.Equals(_info.PluginId, WorktreeHygienePaths.PluginId, StringComparison.Ordinal)
                    && root.TryGetProperty("id", out var openWorktreeId):
                    // Only the id is taken from the page. The core finds the folder in its own workspace list.
                    OpenHygieneWorktree(openWorktreeId.GetString());
                    break;
                case "open-queue" when string.Equals(_info.PluginId, AttentionQueuePaths.PluginId, StringComparison.Ordinal)
                    && root.TryGetProperty("id", out var queueId):
                    // Only the id is taken from the page. The core looks the place up and asks before launching a terminal.
                    _ = OpenAttentionQueueAsync(queueId.GetString());
                    break;
                case "open-usage" when string.Equals(_info.PluginId, UsageLedgerPaths.PluginId, StringComparison.Ordinal)
                    && root.TryGetProperty("id", out var usageId):
                    // Only the id is taken from the page. The core looks up the place in its own index.
                    OpenUsagePlace(usageId.GetString());
                    break;
                case "fix-instruction" when string.Equals(_info.PluginId, InstructionHealthPaths.PluginId, StringComparison.Ordinal)
                    && root.TryGetProperty("id", out var fixId):
                    // Only the id is taken from the page. The core scans again and asks before starting an agent.
                    _ = FixInstructionAsync(fixId.GetString());
                    break;
            }
        }
        catch
        {
            // Malformed message from the page: ignore.
        }
    }

    private void OpenHygieneWorktree(string? itemId)
    {
        if (!WorktreeHygieneNavigation.TryOpen(itemId, out var error))
        {
            PostNotice("warn", error ?? "워크트리를 열 수 없습니다.");
            return;
        }

        Application.Current?.MainWindow?.Activate();
    }

    private void OpenUsagePlace(string? itemId)
    {
        if (!UsageLedgerNavigation.TryOpen(itemId, out var error))
        {
            PostNotice("warn", error ?? "작업을 열 수 없습니다.");
            return;
        }

        Application.Current?.MainWindow?.Activate();
    }

    private void OpenJournalPlace(string? itemId)
    {
        if (!SessionJournalNavigation.TryOpen(itemId, out var error))
        {
            PostNotice("warn", error ?? "세션을 열 수 없습니다.");
            return;
        }

        Application.Current?.MainWindow?.Activate();
    }

    private bool _startBusy;
    private bool _removeBusy;
    private bool _queueBusy;

    private async Task OpenAttentionQueueAsync(string? itemId)
    {
        if (_queueBusy || _closed)
        {
            return;
        }

        _queueBusy = true;
        try
        {
            var result = await AttentionQueueNavigation.OpenAsync(itemId);
            if (result.ShowedTerminal)
            {
                // The plugin catalog covers the terminals in the main window. A sidebar click closes it,
                // and this move does not go through the sidebar.
                if (App.PluginSidebar is { IsCatalogOpen: true } catalog)
                {
                    catalog.IsCatalogOpen = false;
                }

                Application.Current?.MainWindow?.Activate();
            }

            if (result.Kind is AttentionQueueOpenKind.Focused or AttentionQueueOpenKind.Attached)
            {
                return;
            }

            var level = result.Kind switch
            {
                AttentionQueueOpenKind.Opened => "info",
                AttentionQueueOpenKind.Declined => "info",
                _ => "warn"
            };
            PostNotice(level, result.Message);
        }
        catch (Exception ex)
        {
            PostNotice("error", "대기 항목으로 이동하지 못했습니다: " + ex.Message);
        }
        finally
        {
            _queueBusy = false;
        }
    }

    private void OpenPrTraffic(string? itemId)
    {
        var url = PrTrafficNavigation.TryOpenUrl(itemId);
        if (url is null)
        {
            PostNotice("warn", "이 PR을 열 주소를 찾지 못했습니다.");
            return;
        }

        OpenExternal(url);
        AcknowledgePrTraffic(itemId);
    }

    private async Task StartPrTrafficAsync(string? itemId)
    {
        if (_startBusy || _closed)
        {
            return;
        }

        _startBusy = true;
        try
        {
            var row = PrTrafficNavigation.TryRow(itemId);
            if (!PrTrafficStart.MayOffer(row))
            {
                PostNotice("warn", "이 PR은 CI 수정 대상으로 표시되어 있지 않습니다.");
                return;
            }

            if (App.AgentStart is not { } service)
            {
                PostNotice("error", "에이전트 시작 기능을 사용할 수 없습니다.");
                return;
            }

            var item = PrTrafficNavigation.TryItem(itemId);
            if (item is null)
            {
                PostNotice("warn", "항목 정보를 찾을 수 없습니다. 목록이 갱신되었을 수 있으니 다시 시도해 주세요.");
                return;
            }

            AgentStartPlan plan;
            Mouse.OverrideCursor = Cursors.Wait;
            try
            {
                plan = await service.PrepareAsync(item);
            }
            finally
            {
                Mouse.OverrideCursor = null;
            }

            if (!plan.CanStart)
            {
                PostNotice("warn", plan.BlockReason ?? "시작할 수 없습니다.");
                return;
            }

            // The dialog's default button is cancel, so Enter does not start the agent.
            Keyboard.ClearFocus();
            var dialog = new AgentStartDialogWindow(Window.GetWindow(this), plan);
            if (dialog.ShowDialog() != true || !PrTrafficStart.MayRun(row, true))
            {
                return;
            }

            var again = PrTrafficNavigation.TryRow(itemId);
            if (!PrTrafficStart.MayRun(again, true)
                || again!.Number != row!.Number
                || !string.Equals(again.Repo, row.Repo, StringComparison.Ordinal)
                || !string.Equals(again.HostName, row.HostName, StringComparison.OrdinalIgnoreCase))
            {
                PostNotice("warn", "확인하는 동안 PR 상태가 바뀌어 시작하지 않았습니다.");
                return;
            }

            AgentStartResult result;
            Mouse.OverrideCursor = Cursors.Wait;
            try
            {
                result = await service.StartAsync(plan, dialog.SelectedAgent, dialog.ContextText, dialog.SelectedWork);
            }
            finally
            {
                Mouse.OverrideCursor = null;
            }

            PostNotice(result.Succeeded ? "info" : "error", result.Message);
            if (result.Succeeded)
            {
                AcknowledgePrTraffic(itemId);
                Application.Current.MainWindow?.Activate();
            }
        }
        catch (Exception ex)
        {
            PostNotice("error", "에이전트를 시작하지 못했습니다: " + ex.Message);
        }
        finally
        {
            _startBusy = false;
        }
    }

    private bool _fixBusy;

    private async Task FixInstructionAsync(string? itemId)
    {
        if (_fixBusy || _closed)
        {
            return;
        }

        _fixBusy = true;
        try
        {
            var result = await InstructionHealthNavigation.StartAsync(itemId);
            var level = result.Kind switch
            {
                InstructionHealthStartKind.Started => "info",
                InstructionHealthStartKind.Failed => "error",
                _ => "warn"
            };
            PostNotice(level, result.Message);
            if (result.Succeeded)
            {
                Application.Current?.MainWindow?.Activate();
            }
        }
        catch (Exception ex)
        {
            PostNotice("error", "에이전트를 시작하지 못했습니다: " + ex.Message);
        }
        finally
        {
            _fixBusy = false;
        }
    }

    private async Task RemoveWorktreeAsync(string? itemId)
    {
        if (_removeBusy || _closed)
        {
            return;
        }

        _removeBusy = true;
        try
        {
            var result = await WorktreeHygieneNavigation.RemoveAsync(itemId);
            var level = result.Kind switch
            {
                WorktreeHygieneRemovalKind.Removed => "info",
                WorktreeHygieneRemovalKind.Failed => "error",
                _ => "warn"
            };
            PostNotice(level, result.Message);
        }
        catch (Exception ex)
        {
            PostNotice("error", "워크트리를 정리하지 못했습니다: " + ex.Message);
        }
        finally
        {
            _removeBusy = false;
        }
    }

    private async Task StartAgentAsync(string? itemId)
    {
        if (_startBusy || string.IsNullOrWhiteSpace(itemId) || _closed)
        {
            return;
        }

        _startBusy = true;
        try
        {
            if (App.AgentStart is not { } service)
            {
                PostNotice("error", "에이전트 시작 기능을 사용할 수 없습니다.");
                return;
            }

            var itemsFile = new FileInfo(_info.ItemsFilePath);
            if (itemsFile.Exists && itemsFile.Length > PluginItemsLimits.MaxLookupBytes)
            {
                PostNotice("error", PluginItemsLimits.CardOversizeMessage(itemsFile.Length));
                return;
            }

            var item = PluginItems.TryFind(_info.PluginId, _info.ItemsFilePath, itemId);
            if (item is null)
            {
                PostNotice("warn", "항목 정보를 찾을 수 없습니다. 목록이 갱신되었을 수 있으니 다시 시도해 주세요.");
                return;
            }

            AgentStartPlan plan;
            Mouse.OverrideCursor = Cursors.Wait;
            try
            {
                plan = await service.PrepareAsync(item);
            }
            finally
            {
                Mouse.OverrideCursor = null;
            }

            if (!plan.CanStart)
            {
                PostNotice("warn", plan.BlockReason ?? "시작할 수 없습니다.");
                return;
            }

            // Release Win32 focus from the WebView2 before entering a modal loop.
            Keyboard.ClearFocus();
            var dialog = new AgentStartDialogWindow(Window.GetWindow(this), plan);
            if (dialog.ShowDialog() != true)
            {
                return;
            }

            AgentStartResult result;
            Mouse.OverrideCursor = Cursors.Wait;
            try
            {
                result = await service.StartAsync(plan, dialog.SelectedAgent, dialog.ContextText, dialog.SelectedWork);
            }
            finally
            {
                Mouse.OverrideCursor = null;
            }

            PostNotice(result.Succeeded ? "info" : "error", result.Message);
            if (result.Succeeded)
            {
                Application.Current.MainWindow?.Activate();
            }
        }
        catch (Exception ex)
        {
            PostNotice("error", $"에이전트를 시작하지 못했습니다: {ex.Message}");
        }
        finally
        {
            _startBusy = false;
        }
    }

    // ---- the card page manages fields the manifest marks "hidden" (e.g. repo-watch's servers) ----

    private const int MaxManagedJsonChars = 64 * 1024;

    /// <summary>{ type: "config", config: { key: value } } for the card-managed fields only.</summary>
    private void PostManagedConfig()
    {
        if (_closed || CardWebView.CoreWebView2 is not { } core || App.Plugins?.GetManagedConfig(_info.PluginId) is not { } managed)
        {
            return;
        }

        var config = new JsonObject();
        foreach (var (key, text) in managed)
        {
            try
            {
                config[key] = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                config[key] = null;
            }
        }

        core.PostWebMessageAsJson(new JsonObject { ["type"] = "config", ["config"] = config }.ToJsonString());
    }

    private async Task SaveManagedConfigAsync(string? key, string json)
    {
        if (_closed || App.Plugins is not { } plugins || string.IsNullOrWhiteSpace(key) || json.Length > MaxManagedJsonChars)
        {
            PostMessage(new JsonObject { ["type"] = "config-saved", ["ok"] = false, ["message"] = "저장할 수 없는 내용입니다." });
            return;
        }

        var id = _info.PluginId;
        // Saving re-checks gh/glab login (starts a process): keep it off the UI thread.
        var result = await Task.Run(() => plugins.SaveManagedConfig(id, key, json));
        var errors = new JsonObject();
        foreach (var (k, message) in result.Errors)
        {
            errors[k] = message;
        }

        PostMessage(new JsonObject
        {
            ["type"] = "config-saved",
            ["ok"] = result.Succeeded,
            ["errors"] = errors,
            ["message"] = result.Succeeded ? null : result.Errors.Values.FirstOrDefault() ?? "저장하지 못했습니다.",
        });
        PostManagedConfig();
    }

    /// <summary>Runs the plugin's discover script for the values the page sends and answers { type: "discover-result", id, ok, options, message }.</summary>
    private async Task DiscoverForPageAsync(JsonElement request)
    {
        var requestId = request.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (request.TryGetProperty("values", out var valuesEl) && valuesEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in valuesEl.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).Take(20))
            {
                values[prop.Name] = prop.Value.GetString()![..Math.Min(prop.Value.GetString()!.Length, 500)];
            }
        }

        if (_closed || App.Plugins is not { } plugins)
        {
            return;
        }

        var pluginId = _info.PluginId;
        var result = await Task.Run(() => plugins.Discover(pluginId, values));
        var options = new JsonArray();
        foreach (var o in result.Options)
        {
            options.Add(new JsonObject { ["value"] = o.Value, ["label"] = o.Label, ["group"] = o.Group });
        }

        PostMessage(new JsonObject
        {
            ["type"] = "discover-result",
            ["id"] = requestId,
            ["ok"] = result.Succeeded,
            ["options"] = options,
            ["message"] = result.Message,
        });
    }

    private void PostMessage(JsonObject message)
    {
        if (!_closed && CardWebView.CoreWebView2 is { } core)
        {
            core.PostWebMessageAsJson(message.ToJsonString());
        }
    }

    private void PostNotice(string level, string text)
    {
        if (_closed || CardWebView.CoreWebView2 is not { } core)
        {
            return;
        }

        core.PostWebMessageAsJson(new JsonObject { ["type"] = "notice", ["level"] = level, ["text"] = text }.ToJsonString());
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

    private void FocusItem(string itemId)
    {
        if (_closed || string.IsNullOrWhiteSpace(itemId))
        {
            return;
        }

        if (_hasPostedData && CardWebView.CoreWebView2 is { } core)
        {
            core.PostWebMessageAsJson(new JsonObject { ["type"] = "focus-item", ["id"] = itemId }.ToJsonString());
            return;
        }

        _pendingFocusItemId = itemId;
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
            // Read before the file itself, so it is never later than the list that gets posted below.
            DateTime? writtenUtc = IsPrTrafficCard ? File.GetLastWriteTimeUtc(info.FullName) : null;
            var load = PluginItemsFile.LoadForCard(info.FullName);
            switch (load.Status)
            {
                case PluginItemsCardStatus.Missing:
                case PluginItemsCardStatus.Unreadable:
                    // No file yet, or a rename in progress. Keep the waiting state or the last good page.
                    return;
                case PluginItemsCardStatus.Oversize:
                    RememberFile(info);
                    ShowOversize(load.ErrorMessage ?? PluginItemsLimits.CardOversizeMessage(info.Length));
                    return;
                case PluginItemsCardStatus.Ready when load.Json is { } json:
                    var payload = JsonNode.Parse(json);
                    RememberFile(info);
                    ClearOversize();
                    _hasPostedData = true;
                    core.PostWebMessageAsJson(new JsonObject { ["type"] = "data", ["payload"] = payload }.ToJsonString());
                    if (writtenUtc is not null)
                    {
                        _prTrafficPostedUtc = writtenUtc;
                        if (IsVisible)
                        {
                            _prTrafficShownUtc = writtenUtc;
                        }
                    }

                    if (_pendingFocusItemId is { Length: > 0 } pendingId)
                    {
                        _pendingFocusItemId = null;
                        core.PostWebMessageAsJson(new JsonObject { ["type"] = "focus-item", ["id"] = pendingId }.ToJsonString());
                    }

                    return;
            }
        }
        catch
        {
            // Unreadable or half-written JSON: keep showing the previous data.
        }
    }

    private void RememberFile(FileInfo info)
    {
        _lastWriteUtc = info.LastWriteTimeUtc;
        _lastLength = info.Length;
    }

    /// <summary>
    /// A file the page must not render. If rows are already on screen, keep them (agent start re-reads the file)
    /// and explain the new file with a banner. The first open has nothing to keep, so the error replaces the
    /// waiting page instead of looking like an empty list.
    /// </summary>
    private void ShowOversize(string message)
    {
        if (_hasPostedData)
        {
            DataErrorText.Text = message;
            DataErrorBanner.Visibility = Visibility.Visible;
            return;
        }

        DataErrorBanner.Visibility = Visibility.Collapsed;
        ShowError(message);
    }

    private void ClearOversize()
    {
        DataErrorBanner.Visibility = Visibility.Collapsed;
        DataErrorText.Text = string.Empty;
        if (CardWebView.Visibility != Visibility.Visible)
        {
            ErrorText.Visibility = Visibility.Collapsed;
            ErrorText.Text = string.Empty;
            CardWebView.Visibility = Visibility.Visible;
        }
    }

    private void ShowError(string message)
    {
        CardWebView.Visibility = Visibility.Collapsed;
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
