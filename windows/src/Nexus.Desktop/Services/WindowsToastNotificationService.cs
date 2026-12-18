using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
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
/// Registers a per-user AUMID and explicit process AppUserModelID, renders crisp PNG
/// app badges, supports inline quick-reply, syncs OS toast close (x) to phone dismissal,
/// and falls back to NotifyIcon balloon tips if native toasts are unavailable.
/// </summary>
public sealed class WindowsToastNotificationService : IDisposable
{
    public const string AppUserModelId = "Nexus.Desktop";
    private const string ReplyInputId = "reply";

    private readonly Dispatcher _dispatcher;
    private readonly Action _onOpenNotifications;
    private readonly Action? _onOpenFiles;
    private readonly Action<string> _onDismissNotification;
    private readonly Action<string, string>? _onReplyNotification;
    private readonly Action<string, string>? _fallbackShowNotice;
    private readonly ConcurrentDictionary<string, string?> _badgeUriCache = new(StringComparer.OrdinalIgnoreCase);

    private ToastNotifier? _notifier;
    private string? _nexusIconUri;
    private string? _badgeCacheDir;
    private bool _initialized;
    private bool _disposed;

    public WindowsToastNotificationService(
        Dispatcher dispatcher,
        Action onOpenNotifications,
        Action<string> onDismissNotification,
        Action<string, string>? fallbackShowNotice = null,
        Action<string, string>? onReplyNotification = null,
        Action? onOpenFiles = null)
    {
        _dispatcher = dispatcher;
        _onOpenNotifications = onOpenNotifications;
        _onOpenFiles = onOpenFiles;
        _onDismissNotification = onDismissNotification;
        _onReplyNotification = onReplyNotification;
        _fallbackShowNotice = fallbackShowNotice;
    }

    public bool IsNativeToastAvailable { get; private set; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string appId);

    public static void TrySetProcessAppUserModelId()
    {
        try
        {
            _ = SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
        }
        catch
        {
            // Best-effort process AUMID binding
        }
    }

    public void Initialize()
    {
        if (_initialized || _disposed) return;
        _initialized = true;

        try
        {
            TrySetProcessAppUserModelId();
            EnsureAssetsAndAumidRegistered();
            _notifier = ToastNotificationManager.CreateToastNotifier(AppUserModelId);
            IsNativeToastAvailable = _notifier is not null;
            if (IsNativeToastAvailable)
            {
                // Clear stale toasts from previous runs whose COM event handlers are gone.
                ClearAllNotifications();
            }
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
        bool isUpdate,
        bool canReply = false,
        string? replyPlaceholder = null,
        bool hideContent = false,
        string? packageName = null,
        string? appIconBase64 = null)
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
            if (!hideContent && !string.IsNullOrWhiteSpace(packageName) && !string.IsNullOrWhiteSpace(appIconBase64))
            {
                TrySavePhoneAppIcon(packageName, appIconBase64);
            }

            var logoUri = hideContent
                ? _nexusIconUri
                : GetOrCreateAppBadgeUri(appName, packageName) ?? _nexusIconUri;

            var xmlText = BuildToastXmlString(
                notificationId: notificationId,
                appName: appName,
                deviceName: deviceName,
                title: title,
                body: body,
                logoUri: logoUri,
                canReply: canReply && !hideContent && _onReplyNotification is not null,
                replyPlaceholder: replyPlaceholder,
                canDismiss: canDismiss);

            var doc = new XmlDocument();
            doc.LoadXml(xmlText);

            var toast = new ToastNotification(doc)
            {
                Tag = MakeTag(notificationId),
                Group = MakeGroup(deviceId),
                SuppressPopup = isUpdate && !canReply && !IsMessagingApp(appName)
            };

            toast.Activated += (_, args) =>
            {
                var activatedArgs = args as ToastActivatedEventArgs;
                var argStr = activatedArgs?.Arguments ?? string.Empty;
                var replyText = ExtractReplyText(activatedArgs);
                _dispatcher.BeginInvoke(() =>
                {
                    if (argStr.StartsWith("reply|", StringComparison.Ordinal))
                    {
                        var id = argStr["reply|".Length..];
                        if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(replyText))
                        {
                            _onReplyNotification?.Invoke(id, replyText);
                        }
                    }
                    else if (argStr.StartsWith("dismiss|", StringComparison.Ordinal))
                    {
                        var id = argStr["dismiss|".Length..];
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            _onDismissNotification(id);
                        }
                    }
                    else if (argStr.StartsWith("open_files", StringComparison.Ordinal))
                    {
                        (_onOpenFiles ?? _onOpenNotifications)();
                    }
                    else
                    {
                        _onOpenNotifications();
                    }
                });
            };

            if (canDismiss)
            {
                toast.Dismissed += (_, args) =>
                {
                    if (args?.Reason == ToastDismissalReason.UserCanceled)
                    {
                        _dispatcher.BeginInvoke(() => _onDismissNotification(notificationId));
                    }
                };
            }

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

    public void ShowLocalNotice(string title, string body, string? tagKey = null, string? heroImagePath = null, bool openFilesOnClick = false)
    {
        if (_disposed) return;
        if (!_initialized) Initialize();

        if (!IsNativeToastAvailable || _notifier is null)
        {
            _fallbackShowNotice?.Invoke(title, body);
            return;
        }

        try
        {
            var imageUri = TryGetHeroImageUri(heroImagePath);
            var launchArg = openFilesOnClick ? "open_files" : "open_app";
            var xmlText = BuildLocalNoticeXmlString(
                title: title,
                body: body,
                logoUri: _nexusIconUri,
                heroImageUri: imageUri,
                launchArg: launchArg);

            var doc = new XmlDocument();
            doc.LoadXml(xmlText);

            var toast = new ToastNotification(doc)
            {
                Tag = MakeTag(string.IsNullOrWhiteSpace(tagKey) ? $"local|{title}|{DateTimeOffset.UtcNow.Ticks}" : tagKey),
                Group = "nexus_local"
            };
            toast.Activated += (_, _) =>
            {
                _dispatcher.BeginInvoke(() =>
                {
                    if (openFilesOnClick && _onOpenFiles is not null)
                    {
                        _onOpenFiles();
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
            _fallbackShowNotice?.Invoke(title, body);
        }
    }

    public static string BuildLocalNoticeXmlString(
        string title,
        string body,
        string? logoUri,
        string? heroImageUri = null,
        string launchArg = "open_app")
    {
        var escTitle = EscapeXml(string.IsNullOrWhiteSpace(title) ? "Nexus" : title.Trim());
        var cleanBody = DedupeConsecutiveLines(SanitizeXmlControlChars(body ?? string.Empty).Trim());
        var escBody = EscapeXml(cleanBody);
        var logoXml = !string.IsNullOrWhiteSpace(logoUri)
            ? $"<image placement=\"appLogoOverride\" hint-crop=\"circle\" src=\"{EscapeXml(logoUri)}\"/>"
            : string.Empty;
        var bodyXml = !string.IsNullOrWhiteSpace(cleanBody)
            ? $"<text hint-maxLines=\"3\">{escBody}</text>"
            : string.Empty;
        var heroXml = !string.IsNullOrWhiteSpace(heroImageUri)
            ? $"<image src=\"{EscapeXml(heroImageUri)}\"/>"
            : string.Empty;

        return
            $"<toast launch=\"{EscapeXml(launchArg)}\">" +
            "<visual><binding template=\"ToastGeneric\">" +
            logoXml +
            $"<text hint-maxLines=\"1\">{escTitle}</text>" +
            bodyXml +
            heroXml +
            "</binding></visual>" +
            "</toast>";
    }

    private static string? TryGetHeroImageUri(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp")) return null;
        try
        {
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > 20 * 1024 * 1024) return null;
            return new Uri(path).AbsoluteUri;
        }
        catch
        {
            return null;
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

    public static string BuildToastXmlString(
        string notificationId,
        string appName,
        string deviceName,
        string title,
        string body,
        string? logoUri,
        bool canReply,
        string? replyPlaceholder,
        bool canDismiss = false)
    {
        var escApp = EscapeXml(string.IsNullOrWhiteSpace(appName) ? "Phone" : appName.Trim());
        var escDevice = EscapeXml(string.IsNullOrWhiteSpace(deviceName) ? "Android" : deviceName.Trim());
        var escTitle = EscapeXml(string.IsNullOrWhiteSpace(title) ? (string.IsNullOrWhiteSpace(appName) ? "Notification" : appName.Trim()) : title.Trim());
        var cleanBody = DedupeConsecutiveLines(SanitizeXmlControlChars(body ?? string.Empty).Trim());
        var escBody = EscapeXml(cleanBody);
        var escId = EscapeXml(notificationId ?? string.Empty);

        var logoXml = !string.IsNullOrWhiteSpace(logoUri)
            ? $"<image placement=\"appLogoOverride\" hint-crop=\"circle\" src=\"{EscapeXml(logoUri)}\"/>"
            : string.Empty;

        var bodyXml = !string.IsNullOrWhiteSpace(cleanBody)
            ? $"<text hint-maxLines=\"3\">{escBody}</text>"
            : string.Empty;

        var attributionText = string.Equals(title?.Trim(), appName?.Trim(), StringComparison.OrdinalIgnoreCase)
            ? escDevice
            : $"{escApp} · {escDevice}";

        var actionsXml = string.Empty;
        if (canReply)
        {
            var placeholder = string.IsNullOrWhiteSpace(replyPlaceholder)
                ? $"Reply via {(string.IsNullOrWhiteSpace(appName) ? "phone" : appName.Trim())}..."
                : replyPlaceholder.Trim();
            var markReadXml = canDismiss
                ? $"<action content=\"Mark as read\" arguments=\"dismiss|{escId}\"/>"
                : string.Empty;
            actionsXml =
                "<actions>" +
                $"<input id=\"{ReplyInputId}\" type=\"text\" placeHolderContent=\"{EscapeXml(placeholder)}\"/>" +
                $"<action content=\"Send\" arguments=\"reply|{escId}\" hint-inputId=\"{ReplyInputId}\"/>" +
                markReadXml +
                "</actions>";
        }
        else if (canDismiss && IsMessagingApp(appName))
        {
            actionsXml =
                "<actions>" +
                $"<action content=\"Mark as read\" arguments=\"dismiss|{escId}\"/>" +
                "</actions>";
        }

        return
            $"<toast launch=\"open|{escId}\">" +
            "<visual><binding template=\"ToastGeneric\">" +
            logoXml +
            $"<text hint-maxLines=\"1\">{escTitle}</text>" +
            bodyXml +
            $"<text placement=\"attribution\">{attributionText}</text>" +
            "</binding></visual>" +
            actionsXml +
            "</toast>";
    }

    private static string DedupeConsecutiveLines(string text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('\n') < 0) return text;
        var rawLines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var kept = new List<string>(rawLines.Length);
        foreach (var raw in rawLines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (kept.Count > 0 && string.Equals(kept[^1], line, StringComparison.Ordinal))
                continue;
            kept.Add(line);
        }
        return string.Join("\n", kept);
    }

    private static string? ExtractReplyText(ToastActivatedEventArgs? args)
    {
        if (args?.UserInput is null) return null;
        if (!args.UserInput.TryGetValue(ReplyInputId, out var raw) || raw is null) return null;
        var text = raw.ToString()?.Trim();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private void EnsureAssetsAndAumidRegistered()
    {
        var localAssetDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Nexus",
            "Assets");
        Directory.CreateDirectory(localAssetDir);
        _badgeCacheDir = Path.Combine(localAssetDir, "toast-badges");
        Directory.CreateDirectory(_badgeCacheDir);

        var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "nexus.ico");
        var pngPath = Path.Combine(localAssetDir, "nexus_toast.png");

        if (File.Exists(icoPath))
        {
            TryWriteNexusPngFromIcon(icoPath, pngPath);
        }
        else if (!File.Exists(pngPath) && !string.IsNullOrWhiteSpace(Environment.ProcessPath))
        {
            TryWriteNexusPngFromExecutable(Environment.ProcessPath, pngPath);
        }

        var iconForRegistry = File.Exists(pngPath) ? pngPath : (File.Exists(icoPath) ? icoPath : null);
        if (File.Exists(pngPath))
        {
            _nexusIconUri = new Uri(pngPath).AbsoluteUri;
        }
        else if (File.Exists(icoPath))
        {
            _nexusIconUri = new Uri(icoPath).AbsoluteUri;
        }

        using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppUserModelId}");
        key?.SetValue("DisplayName", "Nexus", RegistryValueKind.String);
        if (iconForRegistry is not null)
        {
            key?.SetValue("IconUri", iconForRegistry, RegistryValueKind.String);
        }
    }

    private static void TryWriteNexusPngFromIcon(string icoPath, string pngPath)
    {
        try
        {
            using var icon = new Icon(icoPath, 256, 256);
            using var bmp = icon.ToBitmap();
            bmp.Save(pngPath, ImageFormat.Png);
        }
        catch
        {
            // Ignore icon conversion errors; fallback URI still works
        }
    }

    private static void TryWriteNexusPngFromExecutable(string exePath, string pngPath)
    {
        try
        {
            using var icon = Icon.ExtractAssociatedIcon(exePath);
            if (icon is null) return;
            using var bmp = icon.ToBitmap();
            bmp.Save(pngPath, ImageFormat.Png);
        }
        catch
        {
            // Ignore icon extraction errors
        }
    }

    private void TrySavePhoneAppIcon(string packageName, string appIconBase64)
    {
        if (string.IsNullOrWhiteSpace(_badgeCacheDir) || appIconBase64.Length > 16384) return;
        try
        {
            var bytes = Convert.FromBase64String(appIconBase64.Trim());
            if (bytes.Length < 8 || bytes.Length > 12288) return;
            // Verify PNG signature (89 50 4E 47 0D 0A 1A 0A)
            if (bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47 ||
                bytes[4] != 0x0D || bytes[5] != 0x0A || bytes[6] != 0x1A || bytes[7] != 0x0A)
            {
                return;
            }

            var pkgKey = packageName.Trim().ToLowerInvariant();
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pkgKey)))[..16];
            var filePath = Path.Combine(_badgeCacheDir, $"app_{hash}.png");
            File.WriteAllBytes(filePath, bytes);
            _badgeUriCache[$"pkg:{pkgKey}"] = new Uri(filePath).AbsoluteUri;
        }
        catch
        {
            // Ignore malformed icon payloads; fallback monogram badge still renders
        }
    }

    private string? GetOrCreateAppBadgeUri(string appName, string? packageName = null)
    {
        if (!string.IsNullOrWhiteSpace(packageName) && !string.IsNullOrWhiteSpace(_badgeCacheDir))
        {
            var pkgKey = packageName.Trim().ToLowerInvariant();
            var cachedUri = _badgeUriCache.GetOrAdd($"pkg:{pkgKey}", _ =>
            {
                try
                {
                    var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pkgKey)))[..16];
                    var filePath = Path.Combine(_badgeCacheDir, $"app_{hash}.png");
                    return File.Exists(filePath) ? new Uri(filePath).AbsoluteUri : null;
                }
                catch
                {
                    return null;
                }
            });
            if (cachedUri is not null) return cachedUri;
        }

        if (string.IsNullOrWhiteSpace(appName) || string.IsNullOrWhiteSpace(_badgeCacheDir))
        {
            return null;
        }

        var normalized = appName.Trim();
        return _badgeUriCache.GetOrAdd(normalized, name =>
        {
            try
            {
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name.ToLowerInvariant())))[..16];
                var filePath = Path.Combine(_badgeCacheDir, $"badge_{hash}.png");
                if (!File.Exists(filePath))
                {
                    RenderAppBadgePng(name, filePath);
                }
                return File.Exists(filePath) ? new Uri(filePath).AbsoluteUri : null;
            }
            catch
            {
                return null;
            }
        });
    }

    private static void RenderAppBadgePng(string appName, string outputPath)
    {
        const int size = 96;
        var (bgColor, fgColor) = PickBadgeColors(appName);
        var initial = GetInitial(appName);

        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        using (var bgBrush = new SolidBrush(bgColor))
        {
            g.FillEllipse(bgBrush, 2, 2, size - 4, size - 4);
        }

        using (var borderPen = new Pen(Color.FromArgb(48, 255, 255, 255), 2f))
        {
            g.DrawEllipse(borderPen, 3, 3, size - 6, size - 6);
        }

        using var font = new Font("Segoe UI", 40f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var textBrush = new SolidBrush(fgColor);
        using var format = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center
        };
        g.DrawString(initial, font, textBrush, new RectangleF(0, 1, size, size), format);

        bmp.Save(outputPath, ImageFormat.Png);
    }

    public static bool IsMessagingApp(string? appName)
    {
        if (string.IsNullOrWhiteSpace(appName)) return false;
        var lower = appName.Trim().ToLowerInvariant();
        return lower.Contains("whatsapp")
            || lower.Contains("telegram")
            || lower.Contains("signal")
            || lower.Contains("messages")
            || lower.Contains("sms")
            || lower.Contains("messenger")
            || lower.Contains("instagram")
            || lower.Contains("discord")
            || lower.Contains("slack")
            || lower.Contains("snapchat");
    }

    private static (Color Background, Color Foreground) PickBadgeColors(string appName)
    {
        var lower = appName.ToLowerInvariant();
        if (lower.Contains("whatsapp")) return (Color.FromArgb(37, 211, 102), Color.FromArgb(18, 24, 20));
        if (lower.Contains("telegram")) return (Color.FromArgb(42, 171, 238), Color.White);
        if (lower.Contains("signal")) return (Color.FromArgb(58, 118, 240), Color.White);
        if (lower.Contains("messages") || lower.Contains("sms")) return (Color.FromArgb(26, 115, 232), Color.White);
        if (lower.Contains("gmail") || lower.Contains("mail")) return (Color.FromArgb(234, 67, 53), Color.White);
        if (lower.Contains("instagram")) return (Color.FromArgb(225, 48, 108), Color.White);
        if (lower.Contains("discord")) return (Color.FromArgb(88, 101, 242), Color.White);
        if (lower.Contains("slack")) return (Color.FromArgb(74, 21, 75), Color.White);
        if (lower.Contains("google") || lower.Contains("weather")) return (Color.FromArgb(66, 133, 244), Color.White);
        if (lower.Contains("phone") || lower.Contains("dialer")) return (Color.FromArgb(52, 168, 83), Color.White);

        // Graphite & Citron default for other apps
        return (Color.FromArgb(48, 54, 55), Color.FromArgb(213, 218, 149));
    }

    private static string GetInitial(string appName)
    {
        foreach (var ch in appName.Trim())
        {
            if (char.IsLetterOrDigit(ch))
            {
                return char.ToUpperInvariant(ch).ToString();
            }
        }
        return "N";
    }

    private static string SanitizeXmlControlChars(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (ch >= 0x20 || ch is '\t' or '\n' or '\r')
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    private static string EscapeXml(string value) =>
        SecurityElement.Escape(SanitizeXmlControlChars(value)) ?? string.Empty;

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
