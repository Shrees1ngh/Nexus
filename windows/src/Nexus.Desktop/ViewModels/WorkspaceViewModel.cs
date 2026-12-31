using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using Nexus.Core.Protocol;
using Nexus.Desktop.Services;
using Nexus.Runtime;

namespace Nexus.Desktop.ViewModels;

/// <summary>
/// Manages Workspace presentation state: Continuity handoff/activity, Shared Workspace items,
/// Cross-Device Search, Automation rules &amp; triggers, and workspace-specific Device Health extras.
/// Reads live telemetry/device state from <see cref="DevicesViewModel"/> without duplicating it.
/// Composed inside <see cref="MainViewModel"/>.
/// </summary>
public sealed class WorkspaceViewModel : BaseViewModel
{
    private readonly INexusHostController _controller;
    private readonly DevicesViewModel _devices;
    private readonly ClipboardViewModel _clipboard;
    private readonly FilesViewModel _files;
    private readonly MessagesViewModel _messages;
    private readonly MediaViewModel _media;
    private readonly Func<DesktopSettings> _getSettings;
    private readonly Action<DesktopSettings> _updateSettings;
    private readonly Action<NavSection>? _navigateToSection;
    private readonly Action<FilesTab>? _selectFilesTab;
    private readonly Action<string, bool>? _showHomeFeedback;

    private DeviceViewItem? SelectedDevice => _devices.SelectedDevice;
    private bool HasPairedDevices => _devices.HasPairedDevices;
    private bool SelectedDeviceIsOnline => _devices.SelectedDeviceIsOnline;
    private bool DeviceTelemetryForSelectedDevice => _devices.DeviceTelemetryForSelectedDevice;
    private static string FormatBytes(long bytes) => MainViewModel.FormatBytes(bytes);

    public WorkspaceViewModel(
        INexusHostController controller,
        DevicesViewModel devices,
        ClipboardViewModel clipboard,
        FilesViewModel files,
        MessagesViewModel messages,
        MediaViewModel media,
        Func<DesktopSettings> getSettings,
        Action<DesktopSettings> updateSettings,
        Action<NavSection>? navigateToSection = null,
        Action<FilesTab>? selectFilesTab = null,
        Action<string, bool>? showHomeFeedback = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));
        _clipboard = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _messages = messages ?? throw new ArgumentNullException(nameof(messages));
        _media = media ?? throw new ArgumentNullException(nameof(media));
        _getSettings = getSettings ?? throw new ArgumentNullException(nameof(getSettings));
        _updateSettings = updateSettings ?? throw new ArgumentNullException(nameof(updateSettings));
        _navigateToSection = navigateToSection;
        _selectFilesTab = selectFilesTab;
        _showHomeFeedback = showHomeFeedback;

        SendContinuityTextCommand = new RelayCommand(SendContinuityText);
        AddSharedWorkspaceItemCommand = new RelayCommand(AddSharedWorkspaceItem);
        CopySharedWorkspaceItemCommand = new RelayCommand<string>(CopySharedWorkspaceItem);
        OpenSharedWorkspaceItemCommand = new RelayCommand<string>(OpenSharedWorkspaceItem);
        SendSharedWorkspaceItemToPhoneCommand = new RelayCommand<string>(SendSharedWorkspaceItemToPhone);
        DeleteSharedWorkspaceItemCommand = new RelayCommand<string>(DeleteSharedWorkspaceItem);
        SelectCrossDeviceSearchFilterCommand = new RelayCommand<string>(SelectCrossDeviceSearchFilter);
        ClearCrossDeviceSearchCommand = new RelayCommand(() => CrossDeviceSearchQuery = string.Empty);
        OpenCrossDeviceSearchResultCommand = new RelayCommand<CrossDeviceSearchResultView>(OpenCrossDeviceSearchResult);
        AddAutomationRuleCommand = new RelayCommand(AddAutomationRule);
        ToggleAutomationRuleCommand = new RelayCommand<string>(ToggleAutomationRule);
        RunAutomationRuleNowCommand = new RelayCommand<string>(RunAutomationRuleNow);
        RemoveAutomationRuleCommand = new RelayCommand<string>(RemoveAutomationRule);
    }

    public ObservableCollection<ContinuityActivityItem> ContinuityActivityItems { get; } = [];
    public ObservableCollection<SharedWorkspaceItemView> SharedWorkspaceItems { get; } = [];
    public ObservableCollection<CrossDeviceSearchResultView> CrossDeviceSearchResults { get; } = [];
    public ObservableCollection<AutomationRuleView> AutomationRules { get; } = [];

    public RelayCommand SendContinuityTextCommand { get; }
    public RelayCommand AddSharedWorkspaceItemCommand { get; }
    public RelayCommand<string> CopySharedWorkspaceItemCommand { get; }
    public RelayCommand<string> OpenSharedWorkspaceItemCommand { get; }
    public RelayCommand<string> SendSharedWorkspaceItemToPhoneCommand { get; }
    public RelayCommand<string> DeleteSharedWorkspaceItemCommand { get; }
    public RelayCommand<string> SelectCrossDeviceSearchFilterCommand { get; }
    public RelayCommand ClearCrossDeviceSearchCommand { get; }
    public RelayCommand<CrossDeviceSearchResultView> OpenCrossDeviceSearchResultCommand { get; }
    public RelayCommand AddAutomationRuleCommand { get; }
    public RelayCommand<string> ToggleAutomationRuleCommand { get; }
    public RelayCommand<string> RunAutomationRuleNowCommand { get; }
    public RelayCommand<string> RemoveAutomationRuleCommand { get; }
    // ---- Workspace (Continuity, Shared Workspace, Cross-Device Search, Automation, Device Health) ----
    private string _continuityHandoffText = string.Empty;
    private string? _continuityFeedbackText;
    private bool _continuityFeedbackIsError;
    private string _newSharedItemTitle = string.Empty;
    private string _newSharedItemContent = string.Empty;
    private string? _sharedWorkspaceFeedbackText;
    private bool _sharedWorkspaceFeedbackIsError;
    private string _crossDeviceSearchQuery = string.Empty;
    private string _crossDeviceSearchFilter = "all";
    private string _newAutomationRuleName = string.Empty;
    private AutomationTriggerKind _newAutomationTrigger = AutomationTriggerKind.PhoneConnected;
    private AutomationActionKind _newAutomationAction = AutomationActionKind.ShowDesktopAlert;
    private string? _automationFeedbackText;
    private bool _automationFeedbackIsError;
    private readonly HashSet<string> _lastOnlineDevicesForAutomation = new(StringComparer.Ordinal);
    private bool _automationConnectivityInitialized;
    private readonly Dictionary<string, (int? Battery, bool? IsCharging)> _lastTelemetryForAutomation = new(StringComparer.Ordinal);

    public IReadOnlyList<AutomationOption<AutomationTriggerKind>> AutomationTriggerOptions { get; } =
    [
        new(AutomationTriggerKind.PhoneConnected, "Phone connects"),
        new(AutomationTriggerKind.PhoneDisconnected, "Phone disconnects"),
        new(AutomationTriggerKind.BatteryLow, "Battery low (≤ 20%)"),
        new(AutomationTriggerKind.ChargingStarted, "Charging started")
    ];

    public IReadOnlyList<AutomationOption<AutomationActionKind>> AutomationActionOptions { get; } =
    [
        new(AutomationActionKind.ShowDesktopAlert, "Show status alert"),
        new(AutomationActionKind.SyncFolders, "Sync configured folders"),
        new(AutomationActionKind.RefreshTelemetry, "Refresh phone telemetry"),
        new(AutomationActionKind.PauseMediaDisplay, "Pause media display locally")
    ];

    public string ContinuityHandoffText
    {
        get => _continuityHandoffText;
        set => SetProperty(ref _continuityHandoffText, value ?? string.Empty);
    }

    public string? ContinuityFeedbackText
    {
        get => _continuityFeedbackText;
        private set
        {
            if (SetProperty(ref _continuityFeedbackText, value))
                OnPropertyChanged(nameof(HasContinuityFeedback));
        }
    }

    public bool ContinuityFeedbackIsError
    {
        get => _continuityFeedbackIsError;
        private set => SetProperty(ref _continuityFeedbackIsError, value);
    }

    public bool HasContinuityFeedback => !string.IsNullOrWhiteSpace(_continuityFeedbackText);
    public bool HasContinuityActivity => ContinuityActivityItems.Count > 0;
    public bool HasNoContinuityActivity => ContinuityActivityItems.Count == 0;

    public string NewSharedItemTitle
    {
        get => _newSharedItemTitle;
        set => SetProperty(ref _newSharedItemTitle, value ?? string.Empty);
    }

    public string NewSharedItemContent
    {
        get => _newSharedItemContent;
        set => SetProperty(ref _newSharedItemContent, value ?? string.Empty);
    }

    public string? SharedWorkspaceFeedbackText
    {
        get => _sharedWorkspaceFeedbackText;
        private set
        {
            if (SetProperty(ref _sharedWorkspaceFeedbackText, value))
                OnPropertyChanged(nameof(HasSharedWorkspaceFeedback));
        }
    }

    public bool SharedWorkspaceFeedbackIsError
    {
        get => _sharedWorkspaceFeedbackIsError;
        private set => SetProperty(ref _sharedWorkspaceFeedbackIsError, value);
    }

    public bool HasSharedWorkspaceFeedback => !string.IsNullOrWhiteSpace(_sharedWorkspaceFeedbackText);
    public bool HasSharedWorkspaceItems => SharedWorkspaceItems.Count > 0;
    public bool HasNoSharedWorkspaceItems => SharedWorkspaceItems.Count == 0;

    public string CrossDeviceSearchQuery
    {
        get => _crossDeviceSearchQuery;
        set
        {
            if (SetProperty(ref _crossDeviceSearchQuery, value ?? string.Empty))
            {
                RebuildCrossDeviceSearchResults();
                OnPropertyChanged(nameof(HasCrossDeviceSearchQuery));
            }
        }
    }

    public bool HasCrossDeviceSearchQuery => !string.IsNullOrWhiteSpace(_crossDeviceSearchQuery);
    public string CrossDeviceSearchFilter => _crossDeviceSearchFilter;
    public bool IsSearchFilterAll => _crossDeviceSearchFilter == "all";
    public bool IsSearchFilterFiles => _crossDeviceSearchFilter == "files";
    public bool IsSearchFilterGallery => _crossDeviceSearchFilter == "gallery";
    public bool IsSearchFilterNotes => _crossDeviceSearchFilter == "notes";
    public bool IsSearchFilterMessages => _crossDeviceSearchFilter == "messages";
    public bool IsSearchFilterClipboard => _crossDeviceSearchFilter == "clipboard";
    public bool HasCrossDeviceSearchResults => CrossDeviceSearchResults.Count > 0;
    public bool HasNoCrossDeviceSearchResults => CrossDeviceSearchResults.Count == 0;
    public string CrossDeviceSearchSummaryText =>
        string.IsNullOrWhiteSpace(_crossDeviceSearchQuery)
            ? $"{CrossDeviceSearchResults.Count} indexed item{(CrossDeviceSearchResults.Count == 1 ? "" : "s")} available across connected & local sources."
            : $"{CrossDeviceSearchResults.Count} result{(CrossDeviceSearchResults.Count == 1 ? "" : "s")} for \"{_crossDeviceSearchQuery.Trim()}\"";

    public string NewAutomationRuleName
    {
        get => _newAutomationRuleName;
        set => SetProperty(ref _newAutomationRuleName, value ?? string.Empty);
    }

    public AutomationTriggerKind NewAutomationTrigger
    {
        get => _newAutomationTrigger;
        set => SetProperty(ref _newAutomationTrigger, value);
    }

    public AutomationActionKind NewAutomationAction
    {
        get => _newAutomationAction;
        set => SetProperty(ref _newAutomationAction, value);
    }

    public string? AutomationFeedbackText
    {
        get => _automationFeedbackText;
        private set
        {
            if (SetProperty(ref _automationFeedbackText, value))
                OnPropertyChanged(nameof(HasAutomationFeedback));
        }
    }

    public bool AutomationFeedbackIsError
    {
        get => _automationFeedbackIsError;
        private set => SetProperty(ref _automationFeedbackIsError, value);
    }

    public bool HasAutomationFeedback => !string.IsNullOrWhiteSpace(_automationFeedbackText);
    public bool HasAutomationRules => AutomationRules.Count > 0;
    public bool HasNoAutomationRules => AutomationRules.Count == 0;

    public string HealthChargingValueText
    {
        get
        {
            var dev = SelectedDevice;
            if (dev is null || !dev.IsAuthenticatedOnline) return "—";
            var telemetry = _controller.GetDeviceTelemetrySnapshot(dev.DeviceId)?.LatestTelemetry;
            if (telemetry is null) return "Unknown";
            return telemetry.ChargingState switch
            {
                DeviceChargingStates.Charging => "Charging",
                DeviceChargingStates.Full => "Full",
                DeviceChargingStates.Discharging => "On battery",
                DeviceChargingStates.NotCharging => "Not charging",
                _ => "Unknown"
            };
        }
    }

    public string HealthChargingSubtext
    {
        get
        {
            var dev = SelectedDevice;
            if (dev is null) return "No paired phone selected";
            if (!dev.IsAuthenticatedOnline) return "Phone is offline";
            var snap = _controller.GetDeviceTelemetrySnapshot(dev.DeviceId);
            if (snap is null || !snap.SupportedByPeer) return "Telemetry unavailable";
            if (snap.RemoteSharingDisabled) return "Sharing paused on phone";
            var telemetry = snap.LatestTelemetry;
            if (telemetry is null) return "Waiting for telemetry";
            return telemetry.PowerSaveMode == true ? "Power-saving mode is active" : "Normal power mode";
        }
    }

    public string HealthStorageReadinessValueText
    {
        get
        {
            var syncCount = _getSettings().FolderSyncPairs?.Count ?? 0;
            if (SelectedDevice is not { IsAuthenticatedOnline: true } dev)
                return syncCount == 0 ? "Offline" : $"{syncCount} sync pair{(syncCount == 1 ? "" : "s")}";
            var storageSnap = _controller.GetPhoneStorageSnapshot(dev.DeviceId);
            var gallerySnap = _controller.GetPhoneGallerySnapshot(dev.DeviceId);
            if (storageSnap.AccessGranted && gallerySnap.AccessGranted) return "Ready";
            if (storageSnap.AccessGranted || gallerySnap.AccessGranted) return "Partial";
            return "Needs access";
        }
    }

    public string HealthStorageReadinessSubtext
    {
        get
        {
            var syncCount = _getSettings().FolderSyncPairs?.Count ?? 0;
            if (SelectedDevice is not { IsAuthenticatedOnline: true } dev)
                return $"{syncCount} folder sync pair{(syncCount == 1 ? "" : "s")} configured";
            var storageSnap = _controller.GetPhoneStorageSnapshot(dev.DeviceId);
            var gallerySnap = _controller.GetPhoneGallerySnapshot(dev.DeviceId);
            var s = storageSnap.AccessGranted ? "Storage OK" : "Storage off";
            var g = gallerySnap.AccessGranted ? "Gallery OK" : "Gallery off";
            return $"{s} · {g} · {syncCount} sync pair{(syncCount == 1 ? "" : "s")}";
        }
    }

    public void RefreshWorkspaceAll()
    {
        RefreshContinuityActivity();
        RefreshSharedWorkspaceItems();
        RebuildCrossDeviceSearchResults();
        RefreshAutomationRules();
        RefreshWorkspaceHealthExtras();
    }

    public bool HasHealthStorageData => TryGetHealthStorageMetrics(out _, out _, out _);

    public double HealthStorageUsedPercent
    {
        get
        {
            if (!TryGetHealthStorageMetrics(out var total, out var avail, out var used)) return 0;
            return Math.Clamp((double)used * 100.0 / total, 0, 100);
        }
    }

    public bool HealthStorageIsHigh => HealthStorageUsedPercent >= 75.0 && HealthStorageUsedPercent < 90.0;
    public bool HealthStorageIsCritical => HealthStorageUsedPercent >= 90.0;

    public string HealthStorageFreeValueText
    {
        get
        {
            if (!TryGetHealthStorageMetrics(out _, out var avail, out _)) return "—";
            return $"{FormatBytes(avail)} free";
        }
    }

    public string HealthStorageUsedDisplay =>
        TryGetHealthStorageMetrics(out _, out _, out var used) ? FormatBytes(used) : "—";

    public string HealthStorageFreeDisplay =>
        TryGetHealthStorageMetrics(out _, out var avail, out _) ? FormatBytes(avail) : "—";

    public string HealthStorageTotalDisplay =>
        TryGetHealthStorageMetrics(out var total, out _, out _) ? FormatBytes(total) : "—";

    public string HealthStoragePercentLabel
    {
        get
        {
            if (!TryGetHealthStorageMetrics(out _, out _, out _)) return "Unavailable";
            var pct = HealthStorageUsedPercent;
            return pct >= 90 ? $"{pct:F0}% used · Low space" : $"{pct:F0}% used";
        }
    }

    public string HealthStorageStatusText
    {
        get
        {
            if (!HasPairedDevices || SelectedDevice is null)
                return "Pair an Android phone to view live internal storage usage.";
            if (!DeviceTelemetryForSelectedDevice)
                return "Device telemetry is turned off in Windows settings.";
            var snap = _devices.SelectedTelemetrySnapshot;
            if (snap is { RemoteSharingDisabled: true })
                return "Device telemetry sharing is turned off on your phone.";
            if (snap?.LatestTelemetry is not { } info)
                return SelectedDeviceIsOnline ? "Waiting for phone telemetry snapshot…" : "Phone is offline.";
            if (info.StorageTotalBytes is not { } total || total <= 0 ||
                info.StorageAvailableBytes is not { } avail || avail < 0 || avail > total)
                return "Install the updated Nexus Android app on your phone to report live storage usage.";
            return snap.IsStale && !snap.IsConnected
                ? "Showing last known internal storage reading while phone is offline."
                : "Internal shared storage reported live via device.info.v1.";
        }
    }

    public string HealthBatteryPercentBadge
    {
        get
        {
            if (!HasPairedDevices || SelectedDevice is null || !DeviceTelemetryForSelectedDevice) return "—";
            var snap = _devices.SelectedTelemetrySnapshot;
            if (snap is { RemoteSharingDisabled: true } || snap?.LatestTelemetry?.BatteryPercent is not { } pct)
                return "—";
            return $"{pct}%";
        }
    }

    public string HealthPowerSourceBadge
    {
        get
        {
            if (!HasPairedDevices || SelectedDevice is null || !DeviceTelemetryForSelectedDevice) return "—";
            var snap = _devices.SelectedTelemetrySnapshot;
            if (snap is { RemoteSharingDisabled: true } || snap?.LatestTelemetry is not { } info)
                return "—";
            return info.PowerSource switch
            {
                DevicePowerSources.Ac => "AC",
                DevicePowerSources.Usb => "USB",
                DevicePowerSources.Wireless => "Wireless",
                DevicePowerSources.Dock => "Dock",
                DevicePowerSources.None => "Battery",
                _ => "Unknown"
            };
        }
    }

    public string HealthConnectionBadgeText =>
        SelectedDeviceIsOnline ? "Online" : (HasPairedDevices ? "Offline" : "Not paired");

    private bool TryGetHealthStorageMetrics(out long totalBytes, out long availableBytes, out long usedBytes)
    {
        totalBytes = 0;
        availableBytes = 0;
        usedBytes = 0;
        if (!HasPairedDevices || SelectedDevice is null || !DeviceTelemetryForSelectedDevice) return false;
        var snap = _devices.SelectedTelemetrySnapshot;
        if (snap is { RemoteSharingDisabled: true } || snap?.LatestTelemetry is not { } info) return false;
        if (info.StorageTotalBytes is not { } total || total <= 0 || info.StorageAvailableBytes is not { } avail) return false;
        if (avail < 0 || avail > total) return false;
        totalBytes = total;
        availableBytes = avail;
        usedBytes = total - avail;
        return true;
    }

    public void RefreshWorkspaceHealthExtras()
    {
        OnPropertyChanged(nameof(HealthChargingValueText));
        OnPropertyChanged(nameof(HealthChargingSubtext));
        OnPropertyChanged(nameof(HealthStorageReadinessValueText));
        OnPropertyChanged(nameof(HealthStorageReadinessSubtext));
        OnPropertyChanged(nameof(HasHealthStorageData));
        OnPropertyChanged(nameof(HealthStorageUsedPercent));
        OnPropertyChanged(nameof(HealthStorageIsHigh));
        OnPropertyChanged(nameof(HealthStorageIsCritical));
        OnPropertyChanged(nameof(HealthStorageFreeValueText));
        OnPropertyChanged(nameof(HealthStorageUsedDisplay));
        OnPropertyChanged(nameof(HealthStorageFreeDisplay));
        OnPropertyChanged(nameof(HealthStorageTotalDisplay));
        OnPropertyChanged(nameof(HealthStoragePercentLabel));
        OnPropertyChanged(nameof(HealthStorageStatusText));
        OnPropertyChanged(nameof(HealthBatteryPercentBadge));
        OnPropertyChanged(nameof(HealthPowerSourceBadge));
        OnPropertyChanged(nameof(HealthConnectionBadgeText));
    }

    private void SendContinuityText()
    {
        var text = _continuityHandoffText.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            ContinuityFeedbackIsError = true;
            ContinuityFeedbackText = "Enter a link or note to send.";
            return;
        }
        try { System.Windows.Clipboard.SetText(text); } catch { }
        if (SelectedDevice is not { IsAuthenticatedOnline: true } dev)
        {
            ContinuityFeedbackIsError = true;
            ContinuityFeedbackText = "Copied locally. Connect your phone to send it over Wi-Fi.";
            return;
        }
        var (sent, msg) = _controller.PublishClipboard(dev.DeviceId, text, isSensitive: false, requireAutoSyncEnabled: false);
        ContinuityFeedbackIsError = !sent;
        ContinuityFeedbackText = sent
            ? $"Sent to {dev.DeviceName} clipboard."
            : (msg ?? "Copied locally, but could not send to phone clipboard.");
        if (sent) ContinuityHandoffText = string.Empty;
        RefreshContinuityActivity();
    }

    private void RefreshContinuityActivity()
    {
        ContinuityActivityItems.Clear();
        foreach (var t in _files.FileTransfers.Take(3))
        {
            ContinuityActivityItems.Add(new ContinuityActivityItem(
                "Transfer", t.FileName, $"{t.DirectionLabel} {t.PeerDeviceName} · {t.StateLabel}", "Active", "Files"));
        }
        foreach (var h in _files.TransferHistory.Take(4))
        {
            ContinuityActivityItems.Add(new ContinuityActivityItem(
                "File", h.FileName, $"{h.DirectionLabel} {h.PeerDeviceName} · {h.FinalStatusLabel}", h.RelativeTimestamp, "Files"));
        }
        foreach (var c in _clipboard.ClipboardHistoryEntries.Take(4))
        {
            var preview = c.Text.ReplaceLineEndings(" ");
            if (preview.Length > 72) preview = preview[..72] + "…";
            ContinuityActivityItems.Add(new ContinuityActivityItem(
                "Clipboard", preview, c.Direction, c.CreatedAtUtc.ToLocalTime().ToString("t"), "Clipboard"));
        }
        foreach (var n in _messages.Notifications.Take(3))
        {
            ContinuityActivityItems.Add(new ContinuityActivityItem(
                "Message", string.IsNullOrWhiteSpace(n.TitleDisplay) ? n.AppName : n.TitleDisplay, n.AppName, n.TimestampDisplay, "Messages"));
        }
        OnPropertyChanged(nameof(HasContinuityActivity));
        OnPropertyChanged(nameof(HasNoContinuityActivity));
    }

    private void AddSharedWorkspaceItem()
    {
        var content = _newSharedItemContent.Trim();
        if (string.IsNullOrWhiteSpace(content))
        {
            SharedWorkspaceFeedbackIsError = true;
            SharedWorkspaceFeedbackText = "Enter a note or URL before pinning.";
            return;
        }
        var isLink = IsValidHttpUrl(content);
        var title = _newSharedItemTitle.Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            title = isLink && Uri.TryCreate(content, UriKind.Absolute, out var uri)
                ? uri.Host
                : (content.Length > 40 ? content[..40] + "…" : content);
        }
        var list = (_getSettings().SharedWorkspaceItems ?? []).ToList();
        list.Insert(0, new SharedWorkspaceItemRecord(
            Guid.NewGuid().ToString("N"),
            title,
            content,
            isLink,
            DateTimeOffset.UtcNow));
        _updateSettings(_getSettings() with { SharedWorkspaceItems = list });
        NewSharedItemTitle = string.Empty;
        NewSharedItemContent = string.Empty;
        SharedWorkspaceFeedbackIsError = false;
        SharedWorkspaceFeedbackText = isLink ? "Pinned link to shared workspace." : "Pinned note to shared workspace.";
        RefreshSharedWorkspaceItems();
        RebuildCrossDeviceSearchResults();
    }

    private void CopySharedWorkspaceItem(string? id)
    {
        var item = (_getSettings().SharedWorkspaceItems ?? []).FirstOrDefault(x => x.Id == id);
        if (item is null) return;
        try
        {
            System.Windows.Clipboard.SetText(item.Content);
            SharedWorkspaceFeedbackIsError = false;
            SharedWorkspaceFeedbackText = $"Copied \"{item.Title}\" to clipboard.";
        }
        catch { }
    }

    private void OpenSharedWorkspaceItem(string? id)
    {
        var item = (_getSettings().SharedWorkspaceItems ?? []).FirstOrDefault(x => x.Id == id);
        if (item is null || !IsValidHttpUrl(item.Content)) return;
        try
        {
            Process.Start(new ProcessStartInfo(item.Content) { UseShellExecute = true });
        }
        catch { }
    }

    private void SendSharedWorkspaceItemToPhone(string? id)
    {
        var item = (_getSettings().SharedWorkspaceItems ?? []).FirstOrDefault(x => x.Id == id);
        if (item is null) return;
        if (SelectedDevice is not { IsAuthenticatedOnline: true } dev)
        {
            SharedWorkspaceFeedbackIsError = true;
            SharedWorkspaceFeedbackText = "Connect your paired phone first to send.";
            return;
        }
        var (sent, msg) = _controller.PublishClipboard(dev.DeviceId, item.Content, isSensitive: false, requireAutoSyncEnabled: false);
        SharedWorkspaceFeedbackIsError = !sent;
        SharedWorkspaceFeedbackText = sent ? $"Sent \"{item.Title}\" to {dev.DeviceName}." : (msg ?? "Could not send item.");
    }

    private void DeleteSharedWorkspaceItem(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        var list = (_getSettings().SharedWorkspaceItems ?? []).Where(x => x.Id != id).ToList();
        _updateSettings(_getSettings() with { SharedWorkspaceItems = list });
        RefreshSharedWorkspaceItems();
        RebuildCrossDeviceSearchResults();
    }

    private void RefreshSharedWorkspaceItems()
    {
        SharedWorkspaceItems.Clear();
        foreach (var item in _getSettings().SharedWorkspaceItems ?? [])
        {
            SharedWorkspaceItems.Add(new SharedWorkspaceItemView(
                item.Id,
                item.Title,
                item.Content,
                item.IsLink,
                item.IsLink ? "Link" : "Note",
                item.CreatedAtUtc.ToLocalTime().ToString("g")));
        }
        OnPropertyChanged(nameof(HasSharedWorkspaceItems));
        OnPropertyChanged(nameof(HasNoSharedWorkspaceItems));
    }

    private void SelectCrossDeviceSearchFilter(string? filter)
    {
        var next = (filter ?? "all").ToLowerInvariant();
        if (next is not ("all" or "files" or "gallery" or "notes" or "messages" or "clipboard")) return;
        _crossDeviceSearchFilter = next;
        OnPropertyChanged(nameof(CrossDeviceSearchFilter));
        OnPropertyChanged(nameof(IsSearchFilterAll));
        OnPropertyChanged(nameof(IsSearchFilterFiles));
        OnPropertyChanged(nameof(IsSearchFilterGallery));
        OnPropertyChanged(nameof(IsSearchFilterNotes));
        OnPropertyChanged(nameof(IsSearchFilterMessages));
        OnPropertyChanged(nameof(IsSearchFilterClipboard));
        RebuildCrossDeviceSearchResults();
    }

    public static bool MatchesCrossDeviceQuery(string? query, params string?[] fields)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var trimmed = query.Trim();
        return fields.Any(f => !string.IsNullOrWhiteSpace(f) && f.Contains(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private void RebuildCrossDeviceSearchResults()
    {
        var q = _crossDeviceSearchQuery;
        var filter = _crossDeviceSearchFilter;
        var results = new List<CrossDeviceSearchResultView>();

        if (filter is "all" or "notes")
        {
            foreach (var n in _getSettings().SharedWorkspaceItems ?? [])
            {
                if (!MatchesCrossDeviceQuery(q, n.Title, n.Content)) continue;
                results.Add(new CrossDeviceSearchResultView(
                    n.IsLink ? "Link" : "Note", "notes", n.Title, n.Content,
                    n.IsLink ? "Open" : "Copy", n.Content, n.IsLink ? "url" : "copy"));
            }
        }
        if (filter is "all" or "files")
        {
            foreach (var f in _files.PhoneStorageItems)
            {
                if (!MatchesCrossDeviceQuery(q, f.Name, f.Path, f.TypeDisplay)) continue;
                results.Add(new CrossDeviceSearchResultView(
                    "Phone file", "files", f.Name, $"{f.TypeDisplay} · {f.SizeDisplay} · {f.Path}",
                    "Show", f.Path, "phone_storage"));
            }
            foreach (var h in _files.TransferHistory)
            {
                if (!MatchesCrossDeviceQuery(q, h.FileName, h.PeerDeviceName, h.SavedFilePath)) continue;
                results.Add(new CrossDeviceSearchResultView(
                    "Transfer", "files", h.FileName, $"{h.DirectionLabel} {h.PeerDeviceName} · {h.FinalStatusLabel}",
                    h.CanOpenFile ? "Open" : "Show", h.SavedFilePath ?? string.Empty, h.CanOpenFile ? "open_file" : "transfers"));
            }
        }
        if (filter is "all" or "gallery")
        {
            foreach (var g in _files.PhoneGalleryItems)
            {
                if (!MatchesCrossDeviceQuery(q, g.DisplayName, g.MediaType)) continue;
                results.Add(new CrossDeviceSearchResultView(
                    g.IsVideo ? "Video" : "Photo", "gallery", g.DisplayName, "Phone gallery",
                    "View", g.ItemId, "gallery"));
            }
        }
        if (filter is "all" or "messages")
        {
            foreach (var m in _messages.Notifications)
            {
                if (!MatchesCrossDeviceQuery(q, m.TitleDisplay, m.TextDisplay, m.AppName)) continue;
                results.Add(new CrossDeviceSearchResultView(
                    m.AppName, "messages", string.IsNullOrWhiteSpace(m.TitleDisplay) ? m.AppName : m.TitleDisplay, m.TextDisplay,
                    "Open", m.Id, "messages"));
            }
        }
        if (filter is "all" or "clipboard")
        {
            foreach (var c in _clipboard.ClipboardHistoryEntries)
            {
                if (!MatchesCrossDeviceQuery(q, c.Text, c.DetectedValue, c.Direction)) continue;
                var title = c.Text.ReplaceLineEndings(" ");
                if (title.Length > 60) title = title[..60] + "…";
                results.Add(new CrossDeviceSearchResultView(
                    "Clipboard", "clipboard", title, $"{c.Direction} · {c.CreatedAtUtc.ToLocalTime():g}",
                    "Copy", c.Text, "copy"));
            }
        }

        CrossDeviceSearchResults.Clear();
        foreach (var r in results.Take(80)) CrossDeviceSearchResults.Add(r);
        OnPropertyChanged(nameof(HasCrossDeviceSearchResults));
        OnPropertyChanged(nameof(HasNoCrossDeviceSearchResults));
        OnPropertyChanged(nameof(CrossDeviceSearchSummaryText));
    }

    private void OpenCrossDeviceSearchResult(CrossDeviceSearchResultView? result)
    {
        if (result is null) return;
        switch (result.TargetKey)
        {
            case "url":
                if (IsValidHttpUrl(result.Payload))
                {
                    try { Process.Start(new ProcessStartInfo(result.Payload) { UseShellExecute = true }); } catch { }
                }
                break;
            case "copy":
                if (!string.IsNullOrEmpty(result.Payload))
                {
                    try { System.Windows.Clipboard.SetText(result.Payload); } catch { }
                }
                break;
            case "open_file":
                if (!string.IsNullOrWhiteSpace(result.Payload) && File.Exists(result.Payload))
                {
                    try { Process.Start(new ProcessStartInfo(result.Payload) { UseShellExecute = true }); } catch { }
                }
                break;
            case "phone_storage":
                _navigateToSection?.Invoke(NavSection.Files);
                _selectFilesTab?.Invoke(FilesTab.PhoneStorage);
                break;
            case "transfers":
                _navigateToSection?.Invoke(NavSection.Files);
                _selectFilesTab?.Invoke(FilesTab.Transfers);
                break;
            case "gallery":
                _navigateToSection?.Invoke(NavSection.Files);
                _selectFilesTab?.Invoke(FilesTab.Gallery);
                break;
            case "messages":
                _navigateToSection?.Invoke(NavSection.Messages);
                break;
        }
    }

    private void AddAutomationRule()
    {
        var name = _newAutomationRuleName.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            name = $"{FormatAutomationTrigger(_newAutomationTrigger)} → {FormatAutomationAction(_newAutomationAction)}";
        }
        var list = (_getSettings().AutomationRules ?? []).ToList();
        list.Insert(0, new AutomationRuleRecord(
            Guid.NewGuid().ToString("N"),
            name,
            _newAutomationTrigger,
            _newAutomationAction,
            IsEnabled: true,
            LastTriggeredUtc: null,
            LastResult: "Ready"));
        _updateSettings(_getSettings() with { AutomationRules = list });
        NewAutomationRuleName = string.Empty;
        AutomationFeedbackIsError = false;
        AutomationFeedbackText = $"Added rule \"{name}\".";
        RefreshAutomationRules();
    }

    private void ToggleAutomationRule(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        var list = (_getSettings().AutomationRules ?? []).Select(r =>
            r.Id == id ? r with { IsEnabled = !r.IsEnabled } : r).ToList();
        _updateSettings(_getSettings() with { AutomationRules = list });
        RefreshAutomationRules();
    }

    private void RemoveAutomationRule(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        var list = (_getSettings().AutomationRules ?? []).Where(r => r.Id != id).ToList();
        _updateSettings(_getSettings() with { AutomationRules = list });
        RefreshAutomationRules();
    }

    private void RunAutomationRuleNow(string? id)
    {
        var rule = (_getSettings().AutomationRules ?? []).FirstOrDefault(r => r.Id == id);
        if (rule is null) return;
        ExecuteAutomationRule(rule, "Manual test");
    }

    public void EvaluateAutomationForConnectivity(HashSet<string> onlineIds)
    {
        if (!_automationConnectivityInitialized)
        {
            _lastOnlineDevicesForAutomation.Clear();
            foreach (var id in onlineIds) _lastOnlineDevicesForAutomation.Add(id);
            _automationConnectivityInitialized = true;
            return;
        }
        var connected = onlineIds.Where(id => !_lastOnlineDevicesForAutomation.Contains(id)).ToList();
        var disconnected = _lastOnlineDevicesForAutomation.Where(id => !onlineIds.Contains(id)).ToList();
        _lastOnlineDevicesForAutomation.Clear();
        foreach (var id in onlineIds) _lastOnlineDevicesForAutomation.Add(id);

        var rules = (_getSettings().AutomationRules ?? []).Where(r => r.IsEnabled).ToList();
        if (connected.Count > 0)
        {
            foreach (var rule in rules.Where(r => r.Trigger == AutomationTriggerKind.PhoneConnected))
                ExecuteAutomationRule(rule, "Phone connected");
        }
        if (disconnected.Count > 0)
        {
            foreach (var rule in rules.Where(r => r.Trigger == AutomationTriggerKind.PhoneDisconnected))
                ExecuteAutomationRule(rule, "Phone disconnected");
        }
    }

    public void EvaluateAutomationForTelemetry()
    {
        var rules = (_getSettings().AutomationRules ?? []).Where(r => r.IsEnabled).ToList();
        if (rules.Count == 0) return;

        foreach (var dev in _devices.ActiveDevices)
        {
            if (!dev.IsAuthenticatedOnline) continue;
            var snap = _controller.GetDeviceTelemetrySnapshot(dev.DeviceId);
            if (snap is null || !snap.SupportedByPeer || snap.RemoteSharingDisabled) continue;
            var telemetry = snap.LatestTelemetry;
            if (telemetry is null) continue;
            var isCharging = string.Equals(telemetry.ChargingState, DeviceChargingStates.Charging, StringComparison.Ordinal);
            _lastTelemetryForAutomation.TryGetValue(dev.DeviceId, out var prev);
            _lastTelemetryForAutomation[dev.DeviceId] = (telemetry.BatteryPercent, isCharging);

            if (telemetry.BatteryPercent is <= 20 && (prev.Battery is null || prev.Battery > 20))
            {
                foreach (var rule in rules.Where(r => r.Trigger == AutomationTriggerKind.BatteryLow))
                    ExecuteAutomationRule(rule, $"{dev.DeviceName} battery at {telemetry.BatteryPercent}%");
            }
            if (isCharging && prev.IsCharging == false)
            {
                foreach (var rule in rules.Where(r => r.Trigger == AutomationTriggerKind.ChargingStarted))
                    ExecuteAutomationRule(rule, $"{dev.DeviceName} started charging");
            }
        }
    }

    private void ExecuteAutomationRule(AutomationRuleRecord rule, string reason)
    {
        var resultMessage = reason;
        switch (rule.Action)
        {
            case AutomationActionKind.ShowDesktopAlert:
                _showHomeFeedback?.Invoke($"Automation: {rule.Name} ({reason})", false);
                resultMessage = $"Alert shown ({reason})";
                break;
            case AutomationActionKind.SyncFolders:
                _ = _files.SyncAllFolderPairsAsync();
                resultMessage = $"Started folder sync ({reason})";
                break;
            case AutomationActionKind.RefreshTelemetry:
                if (SelectedDevice is { IsAuthenticatedOnline: true } dev)
                {
                    _controller.RequestDeviceTelemetryRefresh(dev.DeviceId);
                    resultMessage = $"Refreshed telemetry ({reason})";
                }
                else
                {
                    resultMessage = "Skipped (phone offline)";
                }
                break;
            case AutomationActionKind.PauseMediaDisplay:
                _media.IsMediaDisplayPausedLocally = true;
                resultMessage = $"Paused media display ({reason})";
                break;
        }
        var updated = (_getSettings().AutomationRules ?? []).Select(r =>
            r.Id == rule.Id
                ? r with { LastTriggeredUtc = DateTimeOffset.UtcNow, LastResult = resultMessage }
                : r).ToList();
        _updateSettings(_getSettings() with { AutomationRules = updated });
        AutomationFeedbackIsError = false;
        AutomationFeedbackText = $"Ran \"{rule.Name}\": {resultMessage}.";
        RefreshAutomationRules();
    }

    private void RefreshAutomationRules()
    {
        AutomationRules.Clear();
        foreach (var r in _getSettings().AutomationRules ?? [])
        {
            var lastRun = r.LastTriggeredUtc.HasValue
                ? $"Last run {r.LastTriggeredUtc.Value.ToLocalTime():g}"
                : "Not run yet";
            AutomationRules.Add(new AutomationRuleView(
                r.Id,
                r.Name,
                r.Trigger,
                FormatAutomationTrigger(r.Trigger),
                r.Action,
                FormatAutomationAction(r.Action),
                r.IsEnabled,
                lastRun,
                r.LastResult ?? "Ready"));
        }
        OnPropertyChanged(nameof(HasAutomationRules));
        OnPropertyChanged(nameof(HasNoAutomationRules));
    }

    private static string FormatAutomationTrigger(AutomationTriggerKind trigger) => trigger switch
    {
        AutomationTriggerKind.PhoneConnected => "Phone connects",
        AutomationTriggerKind.PhoneDisconnected => "Phone disconnects",
        AutomationTriggerKind.BatteryLow => "Battery ≤ 20%",
        AutomationTriggerKind.ChargingStarted => "Charging started",
        _ => trigger.ToString()
    };

    private static string FormatAutomationAction(AutomationActionKind action) => action switch
    {
        AutomationActionKind.ShowDesktopAlert => "Show alert",
        AutomationActionKind.SyncFolders => "Sync folders",
        AutomationActionKind.RefreshTelemetry => "Refresh telemetry",
        AutomationActionKind.PauseMediaDisplay => "Pause media display",
        _ => action.ToString()
    };

    private static bool IsValidHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}