using System.IO;
using System.Text.Json;

namespace Nexus.Desktop.Services;

public sealed record DesktopSettings(
    bool StartWithWindows = false,
    bool StartMinimized = false,
    bool AutoStartHostOnLaunch = false,
    bool MinimizeToTray = false,
    bool CloseToTray = true,
    bool HasSeenTrayNotice = false,
    int SettingsVersion = 0
)
{
    public const int CurrentSettingsVersion = 2;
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

                // One-time migration from initial Phase 4D preview (SettingsVersion < 2)
                // where MinimizeToTray defaulted to true.
                if (loaded.SettingsVersion < DesktopSettings.CurrentSettingsVersion)
                {
                    var migrated = loaded with
                    {
                        MinimizeToTray = false,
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
