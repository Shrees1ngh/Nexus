using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Threading;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Nexus.Desktop.Services;

/// <summary>
/// Native Windows 10/11 Toast notification dispatcher for unpackaged Nexus.Desktop.
/// Registers a per-user AUMID for dev & installed builds, supports in-place tag updates,
/// removal on phone dismissal/redaction, and falls back to NotifyIcon balloon tips if unavailable.
/// </summary>
public sealed class WindowsToastNotificationService : IDisposable
{
    public const string AppUserModelId = "Nexus.Desktop";

    private readonly Dispatcher _dispatcher;
    private readonly Action _onOpenNotifications;
    private readonly Action<string> _onDismissNotification;
    private readonly Action<string, string>? _fallbackShowNotice;
    private ToastNotifier? _notifier;
    private string? _iconUri;
    private bool _initialized;
    private bool _disposed;

    public WindowsToastNotificationService(
        Dispatcher dispatcher,
        Action onOpenNotifications,
        Action<string> onDismissNotification,
        Action<string, string>? fallbackShowNotice = null)
    {
        _dispatcher = dispatcher;
        _onOpenNotifications = onOpenNotifications;
        _onDismissNotification = onDismissNotification;
        _fallbackShowNotice = fallbackShowNotice;
    }

    public bool IsNativeToastAvailable { get; private set; }

    public void Initialize()
    {
        if (_initialized || _disposed) return;
        _initialized = true;

        try
        {
            EnsureAumidRegistered();
            _notifier = ToastNotificationManager.CreateToastNotifier(AppUserModelId);
            IsNativeToastAvailable = _notifier is not null;
        }
        catch
        {
            IsNativeToastAvailable = false;
            _notifier = null;
        }
    }

    public void ShowOrUpdateNotification(
        string notificationId,
        string deviceId,
        string deviceName,
        string appName,
        string title,
        string body,
        bool canDismiss,
        bool isUpdate)
    {
        if (_disposed) return;
        if (!_initialized) Initialize();

        if (!IsNativeToastAvailable || _notifier is null)
        {
            if (!isUpdate)
            {
                _fallbackShowNotice?.Invoke(appName, string.IsNullOrWhiteSpace(body) ? title : $"{title} — {body}");
            }
            return;
        }

        try
        {
            var xml = BuildToastXml(notificationId, appName, deviceName, title, body, canDismiss);
            var toast = new ToastNotification(xml)
            {
                Tag = MakeTag(notificationId),
                Group = MakeGroup(deviceId),
                SuppressPopup = isUpdate
            };

            toast.Activated += (_, args) =>
            {
                var argStr = (args as ToastActivatedEventArgs)?.Arguments ?? string.Empty;
                _dispatcher.BeginInvoke(() =>
                {
                    if (argStr.StartsWith("dismiss|", StringComparison.Ordinal))
                    {
                        var id = argStr["dismiss|".Length..];
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            _onDismissNotification(id);
                        }
                    }
                    else
                    {
                        _onOpenNotifications();
                    }
                });
            };

            _notifier.Show(toast);
        }
        catch
        {
            if (!isUpdate)
            {
                _fallbackShowNotice?.Invoke(appName, string.IsNullOrWhiteSpace(body) ? title : $"{title} — {body}");
            }
        }
    }

    public void RemoveNotification(string deviceId, string notificationId)
    {
        if (_disposed || !IsNativeToastAvailable) return;
        try
        {
            ToastNotificationManager.History.Remove(MakeTag(notificationId), MakeGroup(deviceId), AppUserModelId);
        }
        catch
        {
            // Best-effort OS history cleanup
        }
    }

    public void ClearDeviceNotifications(string deviceId)
    {
        if (_disposed || !IsNativeToastAvailable) return;
        try
        {
            ToastNotificationManager.History.RemoveGroup(MakeGroup(deviceId), AppUserModelId);
        }
        catch
        {
            // Best-effort OS history cleanup
        }
    }

    public void ClearAllNotifications()
    {
        if (_disposed || !IsNativeToastAvailable) return;
        try
        {
            ToastNotificationManager.History.Clear(AppUserModelId);
        }
        catch
        {
            // Best-effort OS history cleanup
        }
    }

    private XmlDocument BuildToastXml(
        string notificationId,
        string appName,
        string deviceName,
        string title,
        string body,
        bool canDismiss)
    {
        var escApp = SecurityElement.Escape(appName) ?? "Phone";
        var escDevice = SecurityElement.Escape(deviceName) ?? "Android";
        var escTitle = SecurityElement.Escape(title) ?? escApp;
        var escBody = SecurityElement.Escape(body) ?? string.Empty;
        var escId = SecurityElement.Escape(notificationId) ?? string.Empty;

        var logoXml = _iconUri is not null
            ? $"<image placement=\"appLogoOverride\" hint-crop=\"circle\" src=\"{SecurityElement.Escape(_iconUri)}\"/>"
            : string.Empty;

        var actionsXml = canDismiss
            ? $"<actions><action content=\"Dismiss\" arguments=\"dismiss|{escId}\" activationType=\"foreground\"/></actions>"
            : string.Empty;

        var xmlText =
            $"<toast launch=\"open|{escId}\" activationType=\"foreground\">" +
            $"<visual><binding template=\"ToastGeneric\">" +
            $"{logoXml}" +
            $"<text>{escTitle}</text>" +
            $"<text>{escBody}</text>" +
            $"<text placement=\"attribution\">{escApp} · {escDevice}</text>" +
            $"</binding></visual>" +
            $"{actionsXml}" +
            $"</toast>";

        var doc = new XmlDocument();
        doc.LoadXml(xmlText);
        return doc;
    }

    private void EnsureAumidRegistered()
    {
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "nexus.ico");
        if (File.Exists(iconPath))
        {
            _iconUri = new Uri(iconPath).AbsoluteUri;
        }

        using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppUserModelId}");
        key?.SetValue("DisplayName", "Nexus", RegistryValueKind.String);
        if (File.Exists(iconPath))
        {
            key?.SetValue("IconUri", iconPath, RegistryValueKind.String);
        }
    }

    private static string MakeTag(string notificationId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(notificationId));
        return Convert.ToHexString(hash)[..16];
    }

    private static string MakeGroup(string deviceId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(deviceId));
        return "d_" + Convert.ToHexString(hash)[..12];
    }

    public void Dispose()
    {
        _disposed = true;
    }
}
