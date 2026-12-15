using Microsoft.Win32;
using Pylon.Core.Plugins.Notifications;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Pylon.Adapters;

/// <summary>
/// Shows native Windows 10/11 toast notifications for unpackaged desktop builds via WinRT
/// <see cref="ToastNotificationManager"/> with a per-user AUMID registered in HKCU.
/// </summary>
public sealed class WindowsToastNotifier : IWindowsToastNotifier
{
    public const string AppUserModelId = "Pylon.Desktop";
    private const int MaxTrackedToasts = 50;

    private readonly object _gate = new();
    private readonly List<ToastNotification> _active = [];
    private bool _aumidRegistered;

    public event Action<string, string?, string?>? Activated;

    public void Show(PluginNotification notification)
    {
        var heading = string.IsNullOrWhiteSpace(notification.KindLabel)
            ? notification.Title
            : $"[{notification.KindLabel}] {notification.Title}";
        var body = notification.Subtitle;
        ShowCore(
            heading,
            body,
            attribution: notification.PluginName,
            pluginId: notification.PluginId,
            itemId: notification.ItemId,
            notificationId: notification.Id);
    }

    public void ShowSummary(string pluginId, string pluginName, int remainingCount)
    {
        if (remainingCount <= 0)
        {
            return;
        }

        ShowCore(
            heading: $"{pluginName}: 외 {remainingCount}건의 새 알림",
            body: "클릭하여 카드를 열고 전체 목록을 확인하세요.",
            attribution: pluginName,
            pluginId: pluginId,
            itemId: null,
            notificationId: null);
    }

    private void ShowCore(
        string heading,
        string body,
        string attribution,
        string pluginId,
        string? itemId,
        string? notificationId)
    {
        try
        {
            EnsureAumidRegistered();

            var xml = BuildToastXml(heading, body, attribution);
            var toast = new ToastNotification(xml)
            {
                Tag = notificationId is { Length: > 0 }
                    ? notificationId[..Math.Min(16, notificationId.Length)]
                    : Guid.NewGuid().ToString("N")[..16],
                Group = pluginId.Length > 16 ? pluginId[..16] : pluginId
            };

            toast.Activated += (_, _) =>
            {
                Untrack(toast);
                Activated?.Invoke(pluginId, itemId, notificationId);
            };
            toast.Dismissed += (_, _) => Untrack(toast);
            toast.Failed += (_, _) => Untrack(toast);

            Track(toast);
            ToastNotificationManager.CreateToastNotifier(AppUserModelId).Show(toast);
        }
        catch
        {
            // Toast notifications may be disabled or unavailable in headless/CI sessions.
        }
    }

    private static XmlDocument BuildToastXml(string heading, string body, string attribution)
    {
        var doc = new XmlDocument();
        var toastEl = doc.CreateElement("toast");
        var visualEl = doc.CreateElement("visual");
        var bindingEl = doc.CreateElement("binding");
        bindingEl.SetAttribute("template", "ToastGeneric");

        AppendText(doc, bindingEl, Truncate(heading, 160));
        if (!string.IsNullOrWhiteSpace(body))
        {
            AppendText(doc, bindingEl, Truncate(body, 200));
        }

        if (!string.IsNullOrWhiteSpace(attribution))
        {
            var attrEl = doc.CreateElement("text");
            attrEl.SetAttribute("placement", "attribution");
            attrEl.AppendChild(doc.CreateTextNode(Truncate(attribution, 80)));
            bindingEl.AppendChild(attrEl);
        }

        visualEl.AppendChild(bindingEl);
        toastEl.AppendChild(visualEl);
        doc.AppendChild(toastEl);
        return doc;
    }

    private static void AppendText(XmlDocument doc, XmlElement parent, string text)
    {
        var el = doc.CreateElement("text");
        el.AppendChild(doc.CreateTextNode(text));
        parent.AppendChild(el);
    }

    private static string Truncate(string text, int maxLength)
    {
        var cleaned = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return cleaned.Length <= maxLength ? cleaned : cleaned[..(maxLength - 1)] + "…";
    }

    private void Track(ToastNotification toast)
    {
        lock (_gate)
        {
            _active.Add(toast);
            while (_active.Count > MaxTrackedToasts)
            {
                _active.RemoveAt(0);
            }
        }
    }

    private void Untrack(ToastNotification toast)
    {
        lock (_gate)
        {
            _active.Remove(toast);
        }
    }

    private void EnsureAumidRegistered()
    {
        if (_aumidRegistered)
        {
            return;
        }

        lock (_gate)
        {
            if (_aumidRegistered)
            {
                return;
            }

            try
            {
                using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppUserModelId}");
                key?.SetValue("DisplayName", "Pylon", RegistryValueKind.String);
                key?.SetValue("ShowInSettings", 1, RegistryValueKind.DWord);
            }
            catch
            {
                // Ignore if registry is restricted.
            }

            _aumidRegistered = true;
        }
    }
}
