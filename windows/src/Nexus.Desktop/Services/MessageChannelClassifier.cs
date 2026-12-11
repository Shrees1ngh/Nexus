using Nexus.Host.Notifications;

namespace Nexus.Desktop.Services;

public sealed record MessageChannelDescriptor(
    string ChannelKey,
    string DisplayName,
    string BadgeGlyph,
    int SortOrder,
    bool IsOtherBucket = false);

/// <summary>
/// Maps mirrored phone notifications into user-facing message channels
/// (<c>SMS</c>, <c>WhatsApp</c>, <c>Telegram</c>, named chat apps, or <c>Other alerts</c>)
/// so Windows presents one dynamic channel tree without requiring separate SMS permissions.
/// </summary>
public static class MessageChannelClassifier
{
    private static readonly HashSet<string> SmsPackageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "com.google.android.apps.messaging",
        "com.samsung.android.messaging",
        "com.android.mms",
        "com.android.messaging",
        "com.microsoft.android.smsorganizer",
        "com.miui.sms",
        "com.oneplus.mms",
        "com.motorola.messaging",
        "com.sonyericsson.conversations",
        "com.asus.message",
        "com.lge.message",
        "com.htc.sense.mms",
        "com.coloros.mms",
        "com.oplus.mms",
        "com.vivo.message",
        "com.textra",
        "com.moez.qksms",
        "org.fossify.messages",
        "com.simplemobiletools.smsmessenger",
        "xyz.klinker.messenger",
        "com.jb.gosms",
        "com.chomp.sms",
        "com.handcent.app.nextsms"
    };

    private static readonly HashSet<string> KnownNonSmsMessagingPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        "com.whatsapp",
        "com.whatsapp.w4b",
        "org.telegram.messenger",
        "org.telegram.messenger.web",
        "org.thunderdog.challegram",
        "tw.nekomimi.nekogram",
        "nekox.messenger",
        "org.thoughtcrime.securesms",
        "com.facebook.orca",
        "com.facebook.mlite",
        "com.instagram.android",
        "com.discord",
        "com.Slack",
        "com.microsoft.teams",
        "com.snapchat.android",
        "com.viber.voip"
    };

    private static readonly Dictionary<string, (string Key, string Label, string Badge, int Order)> NamedChatApps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["org.thoughtcrime.securesms"] = ("signal", "Signal", "Si", 4),
        ["com.facebook.orca"] = ("messenger", "Messenger", "M", 5),
        ["com.facebook.mlite"] = ("messenger", "Messenger", "M", 5),
        ["com.instagram.android"] = ("instagram", "Instagram", "Ig", 6),
        ["com.discord"] = ("discord", "Discord", "D", 7),
        ["com.Slack"] = ("slack", "Slack", "Sl", 8),
        ["com.microsoft.teams"] = ("teams", "Teams", "Tm", 9),
        ["com.viber.voip"] = ("viber", "Viber", "V", 10),
        ["com.snapchat.android"] = ("snapchat", "Snapchat", "Sc", 11)
    };

    public static MessageChannelDescriptor Classify(MirroredNotificationItem item) =>
        Classify(item.PackageName, item.AppName);

    public static MessageChannelDescriptor Classify(string? packageName, string? appName)
    {
        var pkg = packageName?.Trim() ?? string.Empty;
        var app = appName?.Trim() ?? string.Empty;

        if (IsWhatsApp(pkg, app))
        {
            return new MessageChannelDescriptor("whatsapp", "WhatsApp", "W", 2);
        }

        if (IsTelegram(pkg, app))
        {
            return new MessageChannelDescriptor("telegram", "Telegram", "T", 3);
        }

        if (IsSms(pkg, app))
        {
            return new MessageChannelDescriptor("sms", "SMS", "S", 1);
        }

        if (!string.IsNullOrEmpty(pkg) && NamedChatApps.TryGetValue(pkg, out var named))
        {
            return new MessageChannelDescriptor(named.Key, named.Label, named.Badge, named.Order);
        }

        return new MessageChannelDescriptor("other", "Other alerts", "A", 100, IsOtherBucket: true);
    }

    private static bool IsWhatsApp(string pkg, string app) =>
        pkg.Equals("com.whatsapp", StringComparison.OrdinalIgnoreCase) ||
        pkg.Equals("com.whatsapp.w4b", StringComparison.OrdinalIgnoreCase) ||
        pkg.StartsWith("com.whatsapp.", StringComparison.OrdinalIgnoreCase) ||
        app.Contains("whatsapp", StringComparison.OrdinalIgnoreCase);

    private static bool IsTelegram(string pkg, string app) =>
        pkg.Equals("org.telegram.messenger", StringComparison.OrdinalIgnoreCase) ||
        pkg.Equals("org.telegram.messenger.web", StringComparison.OrdinalIgnoreCase) ||
        pkg.Equals("org.thunderdog.challegram", StringComparison.OrdinalIgnoreCase) ||
        pkg.Equals("tw.nekomimi.nekogram", StringComparison.OrdinalIgnoreCase) ||
        pkg.Contains("telegram", StringComparison.OrdinalIgnoreCase) ||
        app.Contains("telegram", StringComparison.OrdinalIgnoreCase);

    private static bool IsSms(string pkg, string app)
    {
        if (!string.IsNullOrEmpty(pkg) && SmsPackageNames.Contains(pkg))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(pkg) && KnownNonSmsMessagingPackages.Contains(pkg))
        {
            return false;
        }

        // Fallback for OEM/regional SMS apps not explicitly listed (never hijack Facebook Messenger).
        return app.Equals("Messages", StringComparison.OrdinalIgnoreCase) ||
               app.Equals("Messages by Google", StringComparison.OrdinalIgnoreCase) ||
               app.Equals("Android Messages", StringComparison.OrdinalIgnoreCase) ||
               app.Equals("Text Messages", StringComparison.OrdinalIgnoreCase) ||
               app.Equals("SMS", StringComparison.OrdinalIgnoreCase) ||
               app.Equals("Messaging", StringComparison.OrdinalIgnoreCase) ||
               app.Equals("SMS Organizer", StringComparison.OrdinalIgnoreCase) ||
               app.Equals("Samsung Messages", StringComparison.OrdinalIgnoreCase) ||
               app.Contains("sms", StringComparison.OrdinalIgnoreCase) ||
               pkg.Equals("com.sec.android.app.mms", StringComparison.OrdinalIgnoreCase) ||
               pkg.Contains(".mms", StringComparison.OrdinalIgnoreCase) ||
               pkg.EndsWith(".sms", StringComparison.OrdinalIgnoreCase);
    }
}
