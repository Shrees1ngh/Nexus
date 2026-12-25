using System.IO;
using System.Text.Json;

namespace Nexus.Desktop.Services;

public enum AppThemePreference
{
    System,
    Light,
    Dark
}

public enum FolderSyncDirection
{
    TwoWay,
    PcToPhone,
    PhoneToPc
}

public sealed record FolderSyncPairRecord(
    string Id,
    string DeviceId,
    string LocalPath,
    string RemotePath,
    FolderSyncDirection Direction = FolderSyncDirection.TwoWay,
    bool AutoSyncOnConnect = false,
    DateTimeOffset? LastSyncedUtc = null,
    string? LastSummary = null);

public sealed record SharedWorkspaceItemRecord(
    string Id,
    string Title,
    string Content,
    bool IsLink,
    DateTimeOffset CreatedAtUtc);

public enum AutomationTriggerKind
{
    PhoneConnected,
    PhoneDisconnected,
    BatteryLow,
    ChargingStarted
}

public enum AutomationActionKind
{
    SyncFolders,
    ShowDesktopAlert,
    RefreshTelemetry,
    PauseMediaDisplay
}

public sealed record AutomationRuleRecord(
    string Id,
    string Name,
    AutomationTriggerKind Trigger,
    AutomationActionKind Action,
    bool IsEnabled = true,
    DateTimeOffset? LastTriggeredUtc = null,
    string? LastResult = null);

public sealed record DesktopSettings(
    bool StartWithWindows = false,
    bool StartMinimized = false,
    bool AutoStartHostOnLaunch = false,
    bool MinimizeToTray = false,
    bool CloseToTray = true,
    bool HasSeenTrayNotice = false,
    bool AutoAcceptTrustedFiles = false,
    IReadOnlyList<string>? AutoAcceptDeviceIds = null,
    int SettingsVersion = 0,
    IReadOnlyList<string>? ClipboardSyncDeviceIds = null,
    IReadOnlyList<string>? ClipboardAutoSendDeviceIds = null,
    IReadOnlyList<string>? ClipboardAutoReceiveDeviceIds = null,
    bool IncludeReceivedClipsInHistory = false,
    bool ClipboardHistoryEnabled = false,
    bool CopyReceivedFilesToClipboard = false,
    IReadOnlyList<string>? NotificationMirrorDeviceIds = null,
    bool ShowDesktopNotificationAlerts = true,
    bool HideNotificationContent = false,
    AppThemePreference ThemePreference = AppThemePreference.Dark,
    bool BackgroundPatternEnabled = true,
    bool InteractiveDoodleIllumination = true,
    bool ReducedMotion = false,
    IReadOnlyList<string>? DisabledDeviceTelemetryIds = null,
    IReadOnlyList<string>? MediaControlDeviceIds = null,
    bool IsMediaDisplayPausedLocally = false,
    bool HideMediaMetadata = false,
    IReadOnlyList<string>? DeviceControlsDeviceIds = null,
    IReadOnlyList<string>? PcRemoteDeviceIds = null,
    IReadOnlyList<string>? PcRemotePowerDisabledDeviceIds = null,
    IReadOnlyList<string>? CallsDeviceIds = null,
    string? PreferredCallSpeakerEndpointId = null,
    string? PreferredCallMicrophoneEndpointId = null,
    IReadOnlyList<FolderSyncPairRecord>? FolderSyncPairs = null,
    IReadOnlyList<SharedWorkspaceItemRecord>? SharedWorkspaceItems = null,
    IReadOnlyList<AutomationRuleRecord>? AutomationRules = null
)
{
    public const int CurrentSettingsVersion = 3;
}

/// <summary>
/// Atomically persists desktop tray and startup preferences in desktop-settings.json
/// without touching DPAPI identity blobs or SQLite trusted-device records.
/// </summary>
public sealed class DesktopSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _settingsPath;
    private readonly object _lock = new();

    public DesktopSettingsStore(string? dataDir = null)
    {
        var baseDir = dataDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Nexus");
        _settingsPath = Path.Combine(baseDir, "desktop-settings.json");
    }

    public string SettingsPath => _settingsPath;

    public (DesktopSettings Settings, string? Warning) Load()
    {
        lock (_lock)
        {
            if (!File.Exists(_settingsPath))
            {
                return (new DesktopSettings(SettingsVersion: DesktopSettings.CurrentSettingsVersion), null);
            }

            try
            {
                var json = File.ReadAllText(_settingsPath);
                var loaded = JsonSerializer.Deserialize<DesktopSettings>(json, JsonOptions);
                if (loaded is null)
                {
                    return (new DesktopSettings(SettingsVersion: DesktopSettings.CurrentSettingsVersion), "Desktop settings file was empty; defaults restored.");
                }

                // One-time migrations:
                // - v1 -> v2: MinimizeToTray defaulted to true in initial preview
                // - v2 -> v3: Reset HasSeenTrayNotice so upgraded users see the new in-app modal until "Don't show again" is checked
                if (loaded.SettingsVersion < DesktopSettings.CurrentSettingsVersion)
                {
                    var migrated = loaded with
                    {
                        MinimizeToTray = loaded.SettingsVersion < 2 ? false : loaded.MinimizeToTray,
                        HasSeenTrayNotice = false,
                        SettingsVersion = DesktopSettings.CurrentSettingsVersion
                    };
                    Save(migrated);
                    return (migrated, null);
                }

                return (loaded, null);
            }
            catch (Exception ex)
            {
                return (new DesktopSettings(SettingsVersion: DesktopSettings.CurrentSettingsVersion), $"Desktop settings file could not be read ({ex.Message}); defaults restored without modifying identities or pairings.");
            }
        }
    }

    public void Save(DesktopSettings settings)
    {
        lock (_lock)
        {
            var dir = Path.GetDirectoryName(_settingsPath)!;
            Directory.CreateDirectory(dir);
            var tempPath = Path.Combine(dir, $"desktop-settings.{Guid.NewGuid():N}.tmp");
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _settingsPath, overwrite: true);
        }
    }
}
