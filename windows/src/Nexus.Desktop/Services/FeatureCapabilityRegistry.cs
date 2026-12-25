namespace Nexus.Desktop.Services;

/// <summary>
/// Authoritative feature capability identifiers aligned with the Nexus roadmap
/// (standalone device chat retired).
/// </summary>
public enum FeatureCapabilityId
{
    DeviceDiscovery,
    SecurePairing,
    AutoReconnect,
    FileSharing,
    NativeOsSharing,
    SmartClipboard,
    NotificationMirroring,
    DeviceTelemetry,
    MediaControls,
    PhoneCalls,
    SmsMessages,
    RemoteFileExplorer,
    PhoneGallery,
    FolderSync,
    WirelessInput,
    RemotePcControls,
    FindMyDevice,
    ScreenMirroring,
    RemotePhoneControl,
    WirelessWebcam,
    SecondScreen,
    MultiDeviceConnections,
    WorkspaceContinuity,
    CrossDeviceSearch,
    SmartAutomation,
    DeviceHealth,
    AiAssistant,
    UsbConnectivity,
    InternetRelay,
    MobileDesktop
}

public enum CapabilityAvailability
{
    ReadyToUse,
    DeviceOffline,
    PermissionRequired,
    PlannedNotImplemented,
    OptionalFuture
}

public sealed record CapabilityDescriptor(
    FeatureCapabilityId Id,
    string Title,
    string Category,
    CapabilityAvailability Availability,
    string StatusLabel,
    string DetailText,
    bool IsImplemented,
    bool CanOperate);

/// <summary>
/// Central registry classifying every Nexus capability honestly against actual runtime
/// implementation, connection state, and permission state.
/// </summary>
public sealed class FeatureCapabilityRegistry
{
    private sealed record CapabilityDefinition(
        FeatureCapabilityId Id,
        string Title,
        string Category,
        bool IsImplemented,
        bool IsOptionalFuture,
        bool RequiresConnectedDevice,
        string ReadyDetail,
        string PlannedDetail);

    private static readonly IReadOnlyDictionary<FeatureCapabilityId, CapabilityDefinition> Definitions =
        new Dictionary<FeatureCapabilityId, CapabilityDefinition>
        {
            [FeatureCapabilityId.DeviceDiscovery] = new(
                FeatureCapabilityId.DeviceDiscovery, "Device discovery", "Connectivity",
                true, false, false,
                "Active mDNS (_nexus._tcp.local.) and BLE presence discovery.",
                string.Empty),
            [FeatureCapabilityId.SecurePairing] = new(
                FeatureCapabilityId.SecurePairing, "Secure pairing", "Security",
                true, false, false,
                "QR pairing with TLS pinning and ECDSA P-256 identity verification.",
                string.Empty),
            [FeatureCapabilityId.AutoReconnect] = new(
                FeatureCapabilityId.AutoReconnect, "Automatic reconnection", "Connectivity",
                true, false, false,
                "Trusted devices reconnect automatically on local network.",
                string.Empty),
            [FeatureCapabilityId.FileSharing] = new(
                FeatureCapabilityId.FileSharing, "File & folder sharing", "Files",
                true, false, true,
                "Resumable encrypted transfers over LAN.",
                string.Empty),
            [FeatureCapabilityId.NativeOsSharing] = new(
                FeatureCapabilityId.NativeOsSharing, "Native OS sharing", "Files",
                true, false, true,
                "Windows Explorer and Send To integration.",
                string.Empty),
            [FeatureCapabilityId.SmartClipboard] = new(
                FeatureCapabilityId.SmartClipboard, "Smart Clipboard", "Clipboard",
                true, false, true,
                "Opt-in encrypted text and image clipboard sync.",
                string.Empty),

            // Implemented Feature 9: Notification Mirroring (notifications.v1)
            [FeatureCapabilityId.NotificationMirroring] = new(
                FeatureCapabilityId.NotificationMirroring, "Notification & message mirroring", "Messages",
                true, false, true,
                "Real-time Android-to-Windows message and alert tree (notifications.v1) with SMS, WhatsApp, Telegram, Mark as read, and Dismiss.",
                string.Empty),
            [FeatureCapabilityId.DeviceTelemetry] = new(
                FeatureCapabilityId.DeviceTelemetry, "Device telemetry & battery", "Home",
                true, false, true,
                "Live battery, charging, thermal, and Android OS telemetry over encrypted LAN (device.info.v1).",
                string.Empty),
            [FeatureCapabilityId.MediaControls] = new(
                FeatureCapabilityId.MediaControls, "Media & audio controls", "Home",
                true, false, true,
                "Control active phone media playback (play, pause, skip, seek) and view artwork over encrypted LAN (media.controls.v1).",
                string.Empty),
            [FeatureCapabilityId.PhoneCalls] = new(
                FeatureCapabilityId.PhoneCalls, "Phone calls & contacts", "Calls",
                true, false, true,
                "View recent calls, search phone contacts, place calls from Windows, and answer/end calls over LAN (calls.v1).",
                string.Empty),
            [FeatureCapabilityId.SmsMessages] = new(
                FeatureCapabilityId.SmsMessages, "Two-way SMS replies", "Messages",
                false, false, true, string.Empty,
                "Two-way carrier SMS sending is planned in Feature 13. Incoming SMS and OTP notifications mirror live under Messages > SMS."),
            [FeatureCapabilityId.RemoteFileExplorer] = new(
                FeatureCapabilityId.RemoteFileExplorer, "Phone storage explorer", "Files",
                true, false, true,
                "Browse accessible Android folders, download files and folders offline, and copy items to Windows Explorer.",
                string.Empty),
            [FeatureCapabilityId.PhoneGallery] = new(
                FeatureCapabilityId.PhoneGallery, "Phone gallery", "Files",
                true, false, true,
                "Browse Android MediaStore photos and videos, view album thumbnails, preview media, and explicitly download or share selections.",
                string.Empty),
            [FeatureCapabilityId.FolderSync] = new(
                FeatureCapabilityId.FolderSync, "Folder synchronization", "Files",
                true, false, true,
                "Sync paired Windows and Android folders over encrypted LAN with size/timestamp diffing, manual Sync now, and optional auto-sync on connect.",
                string.Empty),
            [FeatureCapabilityId.WirelessInput] = new(
                FeatureCapabilityId.WirelessInput, "Wireless keyboard & trackpad", "Tools",
                true, false, true,
                "Control your PC cursor and type text from your Android phone (per-device permission).",
                string.Empty),
            [FeatureCapabilityId.RemotePcControls] = new(
                FeatureCapabilityId.RemotePcControls, "Remote PC & presentation mode", "Tools",
                true, false, true,
                "Advance slides, control master PC volume and media, or lock your PC with confirmation.",
                string.Empty),
            [FeatureCapabilityId.FindMyDevice] = new(
                FeatureCapabilityId.FindMyDevice, "Find My Device", "Tools",
                true, false, true,
                "Ring your connected phone at alarm volume even on silent and stop remotely.",
                string.Empty),
            [FeatureCapabilityId.ScreenMirroring] = new(
                FeatureCapabilityId.ScreenMirroring, "Screen mirroring", "Tools",
                true, false, true,
                "Stream your Android phone display live to Windows over pinned H.264 WebSocket (/ws/screen).",
                string.Empty),
            [FeatureCapabilityId.RemotePhoneControl] = new(
                FeatureCapabilityId.RemotePhoneControl, "Phone controls", "Tools",
                true, false, true,
                "Adjust phone media volume, brightness, Do Not Disturb, flashlight, ring mode, and inspect active audio output using Android public APIs.",
                string.Empty),
            [FeatureCapabilityId.WirelessWebcam] = new(
                FeatureCapabilityId.WirelessWebcam, "Wireless webcam", "Tools",
                true, false, true,
                "Stream your Android camera securely to Windows apps via Nexus Virtual Camera.",
                string.Empty),
            [FeatureCapabilityId.SecondScreen] = new(
                FeatureCapabilityId.SecondScreen, "Second screen (PC cast)", "Tools",
                true, false, true,
                "Cast a Windows monitor live to your phone with optional touch click. (Blank extended virtual monitor requires an IddCx driver.)",
                string.Empty),
            [FeatureCapabilityId.MultiDeviceConnections] = new(
                FeatureCapabilityId.MultiDeviceConnections, "Multiple connected devices", "Connectivity",
                false, false, false, string.Empty,
                "Simultaneous active connections to multiple devices is planned."),
            [FeatureCapabilityId.WorkspaceContinuity] = new(
                FeatureCapabilityId.WorkspaceContinuity, "Cross-device continuity", "Workspace",
                true, false, false,
                "Quick handoff to your phone clipboard, live activity timeline, and pinned local notes & links.",
                string.Empty),
            [FeatureCapabilityId.CrossDeviceSearch] = new(
                FeatureCapabilityId.CrossDeviceSearch, "Cross-device search", "Workspace",
                true, false, false,
                "Search live across loaded phone files, gallery items, notes & links, transfers, messages, and clipboard history.",
                string.Empty),
            [FeatureCapabilityId.SmartAutomation] = new(
                FeatureCapabilityId.SmartAutomation, "Smart automation", "Workspace",
                true, false, false,
                "Run local trigger-based rules when your phone connects, disconnects, starts charging, or drops below 20% battery.",
                string.Empty),
            [FeatureCapabilityId.DeviceHealth] = new(
                FeatureCapabilityId.DeviceHealth, "Device health", "Workspace",
                true, false, true,
                "Battery health status, thermal sensor, power-saving state, and model diagnostics (storage metrics planned in Feature 14).",
                string.Empty),

            // Optional future capabilities
            [FeatureCapabilityId.AiAssistant] = new(
                FeatureCapabilityId.AiAssistant, "Nexus AI Assistant", "Optional future",
                false, true, false, string.Empty,
                "Optional future natural-language assistant."),
            [FeatureCapabilityId.UsbConnectivity] = new(
                FeatureCapabilityId.UsbConnectivity, "Direct USB connectivity", "Optional future",
                false, true, false, string.Empty,
                "Optional future wired USB transport."),
            [FeatureCapabilityId.InternetRelay] = new(
                FeatureCapabilityId.InternetRelay, "Remote connectivity over internet", "Optional future",
                false, true, false, string.Empty,
                "Optional future encrypted relay outside LAN."),
            [FeatureCapabilityId.MobileDesktop] = new(
                FeatureCapabilityId.MobileDesktop, "Mobile desktop & app streaming", "Optional future",
                false, true, false, string.Empty,
                "Optional future desktop mode and app streaming.")
        };

    public CapabilityDescriptor Resolve(
        FeatureCapabilityId id,
        bool hasSelectedDevice,
        bool isDeviceOnline,
        bool hasPermission = true)
    {
        var def = Definitions[id];

        if (def.IsOptionalFuture)
        {
            return new CapabilityDescriptor(
                def.Id, def.Title, def.Category,
                CapabilityAvailability.OptionalFuture,
                "Future option",
                def.PlannedDetail,
                false, false);
        }

        if (!def.IsImplemented)
        {
            return new CapabilityDescriptor(
                def.Id, def.Title, def.Category,
                CapabilityAvailability.PlannedNotImplemented,
                "Coming soon",
                def.PlannedDetail,
                false, false);
        }

        if (!hasPermission)
        {
            return new CapabilityDescriptor(
                def.Id, def.Title, def.Category,
                CapabilityAvailability.PermissionRequired,
                "Permission required",
                $"Grant permission for {def.Title.ToLowerInvariant()} to enable this feature.",
                true, false);
        }

        if (def.RequiresConnectedDevice && (!hasSelectedDevice || !isDeviceOnline))
        {
            return new CapabilityDescriptor(
                def.Id, def.Title, def.Category,
                CapabilityAvailability.DeviceOffline,
                hasSelectedDevice ? "Device disconnected" : "No device connected",
                hasSelectedDevice
                    ? "Connect your paired device to use this feature."
                    : "Pair and connect a device to use this feature.",
                true, false);
        }

        return new CapabilityDescriptor(
            def.Id, def.Title, def.Category,
            CapabilityAvailability.ReadyToUse,
            "Ready to use",
            def.ReadyDetail,
            true, true);
    }

    public IReadOnlyList<CapabilityDescriptor> ResolveAll(bool hasSelectedDevice, bool isDeviceOnline) =>
        Definitions.Keys.Select(id => Resolve(id, hasSelectedDevice, isDeviceOnline)).ToList();
}
