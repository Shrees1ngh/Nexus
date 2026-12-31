using System.Collections.ObjectModel;
using Nexus.Desktop.Services;

namespace Nexus.Desktop.ViewModels;

/// <summary>
/// Manages desktop settings, appearance/theme preferences, Windows startup
/// registration, tray behavior prompts, settings category navigation, and
/// settings search. Composed inside <see cref="MainViewModel"/>.
/// </summary>
public sealed class SettingsViewModel : BaseViewModel
{
    private readonly Func<DesktopSettings> _getSettings;
    private readonly Action<DesktopSettings> _updateSettings;
    private readonly IStartupRegistrationService? _startupService;
    private readonly ThemeManager? _themeManager;
    private readonly Action? _onReducedMotionChanged;

    private string? _startupStatusText;
    private string? _settingsNotice;
    private bool _isCloseToTrayPromptVisible;
    private bool _dontShowCloseToTrayPromptAgain;
    private SettingsCategory _selectedSettingsCategory = SettingsCategory.Appearance;
    private string _settingsSearchQuery = string.Empty;
    private bool _isTroubleshootingExpanded;
    private string? _diagnosticReportNotice;
    private Action? _hideToTrayAction;

    public SettingsViewModel(
        Func<DesktopSettings> getSettings,
        Action<DesktopSettings> updateSettings,
        IStartupRegistrationService? startupService = null,
        ThemeManager? themeManager = null,
        string? initialNotice = null,
        Action? onReducedMotionChanged = null)
    {
        _getSettings = getSettings ?? throw new ArgumentNullException(nameof(getSettings));
        _updateSettings = updateSettings ?? throw new ArgumentNullException(nameof(updateSettings));
        _startupService = startupService;
        _themeManager = themeManager;
        _settingsNotice = initialNotice;
        _onReducedMotionChanged = onReducedMotionChanged;

        ConfirmCloseToTrayPromptCommand = new RelayCommand(ConfirmCloseToTrayPrompt);
        DismissCloseToTrayPromptCommand = new RelayCommand(() => IsCloseToTrayPromptVisible = false);
        SelectSettingsSearchItemCommand = new RelayCommand<SettingsSearchItem>(SelectSettingsSearchItem);

        ReconcileStartupStatus();
    }

    public event Action? TroubleshootingRequested;

    public ObservableCollection<SettingsSearchItem> SettingsSearchResults { get; } = [];

    public RelayCommand ConfirmCloseToTrayPromptCommand { get; }
    public RelayCommand DismissCloseToTrayPromptCommand { get; }
    public RelayCommand<SettingsSearchItem> SelectSettingsSearchItemCommand { get; }

    public bool StartWithWindows
    {
        get => _getSettings().StartWithWindows;
        set
        {
            var current = _getSettings();
            if (current.StartWithWindows == value) return;
            if (_startupService is not null)
            {
                var (ok, err) = _startupService.SetEnabled(value, current.StartMinimized);
                if (!ok)
                {
                    StartupStatusText = err;
                    OnPropertyChanged(nameof(StartWithWindows));
                    return;
                }
            }
            _updateSettings(current with { StartWithWindows = value });
            OnPropertyChanged();
            ReconcileStartupStatus();
        }
    }

    public bool StartMinimized
    {
        get => _getSettings().StartMinimized;
        set
        {
            var current = _getSettings();
            if (current.StartMinimized == value) return;
            var updated = current with { StartMinimized = value };
            _updateSettings(updated);
            OnPropertyChanged();
            if (updated.StartWithWindows && _startupService is not null)
            {
                var (ok, err) = _startupService.SetEnabled(true, value);
                if (!ok) StartupStatusText = err;
                else ReconcileStartupStatus();
            }
        }
    }

    public bool AutoStartHostOnLaunch
    {
        get => _getSettings().AutoStartHostOnLaunch;
        set
        {
            var current = _getSettings();
            if (current.AutoStartHostOnLaunch == value) return;
            _updateSettings(current with { AutoStartHostOnLaunch = value });
            OnPropertyChanged();
        }
    }

    public bool MinimizeToTray
    {
        get => _getSettings().MinimizeToTray;
        set
        {
            var current = _getSettings();
            if (current.MinimizeToTray == value) return;
            _updateSettings(current with { MinimizeToTray = value });
            OnPropertyChanged();
        }
    }

    public bool CloseToTray
    {
        get => _getSettings().CloseToTray;
        set
        {
            var current = _getSettings();
            if (current.CloseToTray == value) return;
            _updateSettings(current with { CloseToTray = value });
            OnPropertyChanged();
        }
    }

    public string? StartupStatusText
    {
        get => _startupStatusText;
        private set => SetProperty(ref _startupStatusText, value);
    }

    public string? SettingsNotice
    {
        get => _settingsNotice;
        set => SetProperty(ref _settingsNotice, value);
    }

    public bool HasSeenTrayNotice => _getSettings().HasSeenTrayNotice;

    public bool IsCloseToTrayPromptVisible
    {
        get => _isCloseToTrayPromptVisible;
        private set => SetProperty(ref _isCloseToTrayPromptVisible, value);
    }

    public bool DontShowCloseToTrayPromptAgain
    {
        get => _dontShowCloseToTrayPromptAgain;
        set => SetProperty(ref _dontShowCloseToTrayPromptAgain, value);
    }

    public void SetHideToTrayAction(Action hideToTrayAction) => _hideToTrayAction = hideToTrayAction;

    public void ShowCloseToTrayPrompt()
    {
        DontShowCloseToTrayPromptAgain = false;
        IsCloseToTrayPromptVisible = true;
    }

    private void ConfirmCloseToTrayPrompt()
    {
        var current = _getSettings();
        if (DontShowCloseToTrayPromptAgain && !current.HasSeenTrayNotice)
        {
            _updateSettings(current with { HasSeenTrayNotice = true });
            OnPropertyChanged(nameof(HasSeenTrayNotice));
        }
        IsCloseToTrayPromptVisible = false;
        _hideToTrayAction?.Invoke();
    }

    public bool TryMarkFirstTrayNotice()
    {
        var current = _getSettings();
        if (current.HasSeenTrayNotice) return false;
        _updateSettings(current with { HasSeenTrayNotice = true });
        SettingsNotice = "Nexus has been minimized to the system tray and is still active in the background. Use 'Exit Nexus' from the tray menu or sidebar to stop the host completely.";
        return true;
    }

    public void ReconcileStartupStatus()
    {
        if (_startupService is null)
        {
            StartupStatusText = null;
            return;
        }
        var state = _startupService.GetState();
        StartupStatusText = state.StatusMessage ?? (state.IsRegistered
            ? $"Registered in Windows Startup ({state.RegisteredCommand})"
            : "Not registered in Windows Startup.");
        var current = _getSettings();
        if (current.StartWithWindows && !state.IsRegistered && !state.IsExternallyDisabled)
        {
            _updateSettings(current with { StartWithWindows = false });
            OnPropertyChanged(nameof(StartWithWindows));
        }
    }

    public SettingsCategory SelectedSettingsCategory
    {
        get => _selectedSettingsCategory;
        set
        {
            if (SetProperty(ref _selectedSettingsCategory, value))
            {
                OnPropertyChanged(nameof(IsSettingsAppearanceSelected));
                OnPropertyChanged(nameof(IsSettingsGeneralSelected));
                OnPropertyChanged(nameof(IsSettingsDevicesSelected));
                OnPropertyChanged(nameof(IsSettingsNotificationsSelected));
                OnPropertyChanged(nameof(IsSettingsFilesSelected));
                OnPropertyChanged(nameof(IsSettingsStorageSelected));
                OnPropertyChanged(nameof(IsSettingsAboutSelected));
            }
        }
    }

    public bool IsSettingsAppearanceSelected { get => _selectedSettingsCategory == SettingsCategory.Appearance; set { if (value) SelectedSettingsCategory = SettingsCategory.Appearance; } }
    public bool IsSettingsGeneralSelected { get => _selectedSettingsCategory == SettingsCategory.General; set { if (value) SelectedSettingsCategory = SettingsCategory.General; } }
    public bool IsSettingsDevicesSelected { get => _selectedSettingsCategory == SettingsCategory.Devices; set { if (value) SelectedSettingsCategory = SettingsCategory.Devices; } }
    public bool IsSettingsNotificationsSelected { get => _selectedSettingsCategory == SettingsCategory.Notifications; set { if (value) SelectedSettingsCategory = SettingsCategory.Notifications; } }
    public bool IsSettingsFilesSelected { get => _selectedSettingsCategory == SettingsCategory.FilesAndSync; set { if (value) SelectedSettingsCategory = SettingsCategory.FilesAndSync; } }
    public bool IsSettingsStorageSelected { get => _selectedSettingsCategory == SettingsCategory.StorageAndPrivacy; set { if (value) SelectedSettingsCategory = SettingsCategory.StorageAndPrivacy; } }
    public bool IsSettingsAboutSelected { get => _selectedSettingsCategory == SettingsCategory.AboutNexus; set { if (value) SelectedSettingsCategory = SettingsCategory.AboutNexus; } }

    public string? DiagnosticReportNotice
    {
        get => _diagnosticReportNotice;
        set => SetProperty(ref _diagnosticReportNotice, value);
    }

    public bool IsTroubleshootingExpanded
    {
        get => _isTroubleshootingExpanded;
        set => SetProperty(ref _isTroubleshootingExpanded, value);
    }

    public string SettingsSearchQuery
    {
        get => _settingsSearchQuery;
        set
        {
            if (SetProperty(ref _settingsSearchQuery, value))
            {
                RefreshSettingsSearchResults();
            }
        }
    }

    public bool HasSettingsSearchQuery => !string.IsNullOrWhiteSpace(_settingsSearchQuery);
    public bool HasSettingsSearchResults => SettingsSearchResults.Count > 0;

    public bool BackgroundPatternEnabled
    {
        get => _getSettings().BackgroundPatternEnabled;
        set
        {
            var current = _getSettings();
            if (current.BackgroundPatternEnabled == value) return;
            _updateSettings(current with { BackgroundPatternEnabled = value });
            OnPropertyChanged();
        }
    }

    public bool InteractiveDoodleIllumination
    {
        get => _getSettings().InteractiveDoodleIllumination;
        set
        {
            var current = _getSettings();
            if (current.InteractiveDoodleIllumination == value) return;
            _updateSettings(current with { InteractiveDoodleIllumination = value });
            OnPropertyChanged();
        }
    }

    public bool ReducedMotion
    {
        get => _getSettings().ReducedMotion;
        set
        {
            var current = _getSettings();
            if (current.ReducedMotion == value) return;
            _updateSettings(current with { ReducedMotion = value });
            OnPropertyChanged();
            _onReducedMotionChanged?.Invoke();
        }
    }

    public AppThemePreference ThemePreference
    {
        get => _getSettings().ThemePreference;
        set
        {
            var current = _getSettings();
            if (current.ThemePreference == value) return;
            _updateSettings(current with { ThemePreference = value });
            _themeManager?.Apply(value);
            OnPropertyChanged(nameof(ThemePreference));
            OnPropertyChanged(nameof(IsSystemThemeSelected));
            OnPropertyChanged(nameof(IsLightThemeSelected));
            OnPropertyChanged(nameof(IsDarkThemeSelected));
        }
    }

    public bool IsSystemThemeSelected { get => ThemePreference == AppThemePreference.System; set { if (value) ThemePreference = AppThemePreference.System; } }
    public bool IsLightThemeSelected { get => ThemePreference == AppThemePreference.Light; set { if (value) ThemePreference = AppThemePreference.Light; } }
    public bool IsDarkThemeSelected { get => ThemePreference == AppThemePreference.Dark; set { if (value) ThemePreference = AppThemePreference.Dark; } }

    private static readonly SettingsSearchItem[] SettingsIndex =
    [
        new("Mode", "Switch between System, Light, or Dark", SettingsCategory.Appearance, "Appearance", "theme dark light system mode color"),
        new("Background pattern", "Show subtle background illustrations", SettingsCategory.Appearance, "Appearance", "wallpaper pattern background doodle"),
        new("Interactive background", "Highlight nearby background icons on hover", SettingsCategory.Appearance, "Appearance", "cursor hover glow illumination highlight"),
        new("Reduced motion", "Minimize animations and transitions", SettingsCategory.Appearance, "Appearance", "motion animation accessibility"),
        new("Start Nexus with Windows", "Launch automatically when you sign in", SettingsCategory.General, "General", "startup boot windows login"),
        new("Start minimized", "Open directly into the system tray", SettingsCategory.General, "General", "minimized tray startup"),
        new("Make Nexus available automatically", "Connect with your paired phone automatically on launch", SettingsCategory.General, "General", "auto host launch connect discoverable"),
        new("Minimize to system tray", "Hide taskbar icon when minimized", SettingsCategory.General, "General", "minimize tray"),
        new("Keep Nexus running when closed", "Stay connected in the background when closing the window", SettingsCategory.General, "General", "close tray background"),
        new("Paired devices", "Pair, disconnect, test, or remove trusted phones", SettingsCategory.Devices, "Devices", "phone pair disconnect remove device trust"),
        new("Show battery & device status", "Display battery level, charging state, and Android version for the selected phone", SettingsCategory.Devices, "Devices", "battery charging telemetry health device info status"),
        new("Control phone media", "Enable opt-in remote playback controls and artwork from the selected phone", SettingsCategory.Devices, "Devices", "media playback music spotify youtube play pause next previous artwork"),
        new("Phone controls", "Enable opt-in remote volume, brightness, Do Not Disturb, torch, and ring mode controls", SettingsCategory.Devices, "Devices", "phone controls volume brightness dnd do not disturb torch flashlight ring vibrate silent audio routing"),
        new("Pause media display on this PC", "Temporarily pause live media display locally on Windows without changing phone sharing", SettingsCategory.Devices, "Devices", "pause media display local pc"),
        new("Hide & discard track titles and artwork on this PC", "Clear and suppress song titles, artist names, and album artwork locally", SettingsCategory.Devices, "Devices", "hide media metadata artwork privacy redaction"),
        new("Mirror phone notifications", "Receive notifications from your paired phone", SettingsCategory.Notifications, "Notifications", "alerts mirror notifications messages sms whatsapp telegram"),
        new("Windows notification pop-ups", "Show desktop alerts for incoming notifications", SettingsCategory.Notifications, "Notifications", "popup toast alert tray"),
        new("Hide notification content", "Redact sensitive notification text", SettingsCategory.Notifications, "Notifications", "privacy redaction hide"),
        new("Pause notification mirroring", "Temporarily pause incoming notifications", SettingsCategory.Notifications, "Notifications", "pause mute notifications"),
        new("Received files destination", "Choose where incoming files are saved", SettingsCategory.FilesAndSync, "Files & Sync", "folder download path destination"),
        new("Auto-accept incoming files", "Save incoming files without prompting", SettingsCategory.FilesAndSync, "Files & Sync", "auto accept files transfer"),
        new("Smart Clipboard", "Synchronize clipboard items with your phone", SettingsCategory.FilesAndSync, "Files & Sync", "clipboard sync auto send receive win+v"),
        new("Secure local clipboard history", "Keep up to 50 encrypted clips for 7 days", SettingsCategory.StorageAndPrivacy, "Storage & Privacy", "clipboard history retention privacy"),
        new("Clear history", "Delete saved clipboard or transfer history", SettingsCategory.StorageAndPrivacy, "Storage & Privacy", "clear delete history storage"),
        new("About Nexus", "Version, repository, open-source licences, and troubleshooting", SettingsCategory.AboutNexus, "About Nexus", "version github license licence about"),
        new("Troubleshoot connection", "Connection availability, test connection, and advanced details", SettingsCategory.AboutNexus, "About Nexus", "port mdns discovery logs fingerprint tls diagnostics host troubleshoot", ExpandTroubleshooting: true)
    ];

    private void RefreshSettingsSearchResults()
    {
        SettingsSearchResults.Clear();
        var q = _settingsSearchQuery.Trim();
        if (!string.IsNullOrEmpty(q))
        {
            foreach (var item in SettingsIndex)
            {
                if (item.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || item.Description.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || item.CategoryLabel.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || item.Keywords.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    SettingsSearchResults.Add(item);
                }
            }
        }
        OnPropertyChanged(nameof(HasSettingsSearchQuery));
        OnPropertyChanged(nameof(HasSettingsSearchResults));
    }

    private void SelectSettingsSearchItem(SettingsSearchItem? item)
    {
        if (item is null) return;
        SelectedSettingsCategory = item.Category;
        if (item.ExpandTroubleshooting)
        {
            IsTroubleshootingExpanded = true;
            TroubleshootingRequested?.Invoke();
        }
        SettingsSearchQuery = string.Empty;
    }
}
