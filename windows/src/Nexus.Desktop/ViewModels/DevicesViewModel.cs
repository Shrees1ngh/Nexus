using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Nexus.Core.Protocol;
using Nexus.Desktop.Services;
using Nexus.Host.Pairing;
using Nexus.Host.Telemetry;
using Nexus.Runtime;
using Nexus.Runtime.Controls;
using Nexus.Runtime.FindPhone;

namespace Nexus.Desktop.ViewModels;

/// <summary>
/// Single source of truth for paired devices, active/selected device state,
/// QR pairing &amp; revocation, device telemetry &amp; health summaries, Find Phone,
/// and remote phone controls (volume, brightness, DND, torch, ring mode).
/// Composed inside <see cref="MainViewModel"/>.
/// </summary>
public sealed class DevicesViewModel : BaseViewModel, IDisposable
{
    private readonly INexusHostController _controller;
    private readonly IUiDispatcher _dispatcher;
    private readonly FeatureCapabilityRegistry _capabilityRegistry;
    private readonly Func<string, bool> _confirmRevoke;
    private readonly Func<string, BitmapImage?> _qrRenderer;
    private readonly Func<DesktopSettings> _getSettings;
    private readonly Action<DesktopSettings> _updateSettings;
    private readonly Func<HostLifecycleState> _getLifecycleState;
    private readonly Func<bool> _getIsTransitioning;
    private readonly Action<bool>? _setIsTransitioning;
    private readonly Func<Task> _startHostAsync;
    private readonly Action<NavSection>? _navigateToSection;
    private readonly Action<string, bool>? _showHomeFeedback;
    private readonly Action? _raiseCommandStates;
    private readonly Action? _refreshAudioBridgeCanExecute;

    private DeviceViewItem? _selectedDevice;
    private bool _suppressNullSelectedDevice;
    private int _trustedCount;
    private int _authenticatedCount;
    private bool _isDevicePreferencesExpanded = true;
    private bool _isPairingVisible;
    private BitmapImage? _pairingQrImage;
    private string _pairingCountdownText = string.Empty;
    private string _pairingStatusText = "Ready to pair a new Android device.";
    private PendingApprovalRequest? _pendingApproval;
    private string _activePairingId = string.Empty;
    private DateTimeOffset? _pairingExpiresAtUtc;
    private string _lastPongText = string.Empty;
    private bool _disposed;

    public DevicesViewModel(
        INexusHostController controller,
        IUiDispatcher dispatcher,
        FeatureCapabilityRegistry capabilityRegistry,
        Func<string, bool> confirmRevoke,
        Func<string, BitmapImage?> qrRenderer,
        Func<DesktopSettings> getSettings,
        Action<DesktopSettings> updateSettings,
        Func<HostLifecycleState> getLifecycleState,
        Func<bool> getIsTransitioning,
        Func<Task> startHostAsync,
        Action<NavSection>? navigateToSection = null,
        Action<string, bool>? showHomeFeedback = null,
        Action? raiseCommandStates = null,
        Action? refreshAudioBridgeCanExecute = null,
        Action<bool>? setIsTransitioning = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _capabilityRegistry = capabilityRegistry ?? throw new ArgumentNullException(nameof(capabilityRegistry));
        _confirmRevoke = confirmRevoke ?? throw new ArgumentNullException(nameof(confirmRevoke));
        _qrRenderer = qrRenderer ?? throw new ArgumentNullException(nameof(qrRenderer));
        _getSettings = getSettings ?? throw new ArgumentNullException(nameof(getSettings));
        _updateSettings = updateSettings ?? throw new ArgumentNullException(nameof(updateSettings));
        _getLifecycleState = getLifecycleState ?? throw new ArgumentNullException(nameof(getLifecycleState));
        _getIsTransitioning = getIsTransitioning ?? throw new ArgumentNullException(nameof(getIsTransitioning));
        _setIsTransitioning = setIsTransitioning;
        _startHostAsync = startHostAsync ?? throw new ArgumentNullException(nameof(startHostAsync));
        _navigateToSection = navigateToSection;
        _showHomeFeedback = showHomeFeedback;
        _raiseCommandStates = raiseCommandStates;
        _refreshAudioBridgeCanExecute = refreshAudioBridgeCanExecute;

        StartPairingCommand = new RelayCommand(StartPairing, () => _getLifecycleState() == HostLifecycleState.Running);
        CancelPairingCommand = new RelayCommand(CancelPairing, () => _isPairingVisible);
        ApprovePairingCommand = new RelayCommand(ApprovePendingPairing, () => _pendingApproval is not null);
        RejectPairingCommand = new RelayCommand(RejectPendingPairing, () => _pendingApproval is not null);
        DisconnectDeviceCommand = new AsyncRelayCommand(DisconnectSelectedDeviceAsync, () => !_getIsTransitioning() && _selectedDevice is { IsAuthenticatedOnline: true });
        RevokeDeviceCommand = new RelayCommand<DeviceViewItem>(RevokeDevice, d => d is not null && !d.IsRevoked);
        SendPingCommand = new RelayCommand(SendPing, () => _selectedDevice is { IsAuthenticatedOnline: true });
        RefreshDeviceTelemetryCommand = new RelayCommand(RefreshDeviceTelemetry, CanRefreshDeviceTelemetry);
        EnablePhoneControlsCommand = new RelayCommand(EnableDeviceControlsQuick, () => CanOfferQuickEnableDeviceControls);
        RefreshPhoneControlsCommand = new RelayCommand(RefreshPhoneControlsState, () => CanRefreshPhoneControls);
        TogglePhoneAudioRouteCommand = new RelayCommand(() => DispatchDeviceControlCommand(DeviceControlTargets.AudioRoute, DeviceControlActions.Toggle), () => CanTogglePhoneAudioRoute);
        TogglePhoneDndCommand = new RelayCommand(() => DispatchDeviceControlCommand(DeviceControlTargets.Dnd, DeviceControlActions.Toggle), () => CanOperatePhoneControls);
        TogglePhoneTorchCommand = new RelayCommand(() => DispatchDeviceControlCommand(DeviceControlTargets.Torch, DeviceControlActions.Toggle), () => CanTogglePhoneTorch);
        CyclePhoneRingModeCommand = new RelayCommand(() => DispatchDeviceControlCommand(DeviceControlTargets.RingMode, DeviceControlActions.CycleRing), () => CanOperatePhoneControls);
        SetPhoneRingModeCommand = new RelayCommand<string>(mode =>
        {
            if (!string.IsNullOrWhiteSpace(mode))
                DispatchDeviceControlCommand(DeviceControlTargets.RingMode, DeviceControlActions.SetMode, modeValue: mode);
        }, mode => CanOperatePhoneControls);
        OpenPhoneControlsCommand = new RelayCommand(OpenPhoneControls);
        TriggerFindPhoneCommand = new RelayCommand(TriggerFindPhone, () => CanTriggerFindPhone);
        PairPhoneCommand = new AsyncRelayCommand(PairPhoneAsync);
        PairFromSelectorCommand = new RelayCommand(() => _ = PairPhoneAsync());
        ManageDeviceCommand = new RelayCommand<DeviceViewItem>(d =>
        {
            if (d is not null) SelectedDevice = d;
            IsDevicePreferencesExpanded = true;
        });

        _controller.DevicesChanged += OnDevicesChanged;
        _controller.PairingApprovalRequested += OnPairingApprovalRequested;
        _controller.PairingStateChanged += OnPairingStateChanged;
        _controller.PongReceived += OnPongReceived;
        _controller.DeviceTelemetryChanged += OnDeviceTelemetryChanged;
        _controller.DeviceControlsChanged += OnDeviceControlsChanged;
        _controller.FindPhoneStateChanged += OnFindPhoneStateChanged;
    }

    public event Action<DeviceViewItem?>? SelectedDeviceChanged;
    public event Action<HashSet<string>>? DevicesRefreshed;
    public event Action? TelemetryChanged;
    public event Action<string>? DeviceRevoked;

    public ObservableCollection<DeviceViewItem> Devices { get; } = [];
    public ObservableCollection<DeviceViewItem> ActiveDevices { get; } = [];

    public RelayCommand StartPairingCommand { get; }
    public RelayCommand CancelPairingCommand { get; }
    public RelayCommand ApprovePairingCommand { get; }
    public RelayCommand RejectPairingCommand { get; }
    public AsyncRelayCommand DisconnectDeviceCommand { get; }
    public RelayCommand<DeviceViewItem> RevokeDeviceCommand { get; }
    public RelayCommand SendPingCommand { get; }
    public RelayCommand RefreshDeviceTelemetryCommand { get; }
    public RelayCommand EnablePhoneControlsCommand { get; }
    public RelayCommand RefreshPhoneControlsCommand { get; }
    public RelayCommand OpenPhoneControlsCommand { get; }
    public RelayCommand TriggerFindPhoneCommand { get; }
    public RelayCommand TogglePhoneAudioRouteCommand { get; }
    public RelayCommand TogglePhoneDndCommand { get; }
    public RelayCommand TogglePhoneTorchCommand { get; }
    public RelayCommand CyclePhoneRingModeCommand { get; }
    public RelayCommand<string> SetPhoneRingModeCommand { get; }
    public AsyncRelayCommand PairPhoneCommand { get; }
    public RelayCommand PairFromSelectorCommand { get; }
    public RelayCommand<DeviceViewItem> ManageDeviceCommand { get; }

    public bool IsDevicePreferencesExpanded
    {
        get => _isDevicePreferencesExpanded;
        set => SetProperty(ref _isDevicePreferencesExpanded, value);
    }

    public string LastPongText
    {
        get => _lastPongText;
        private set => SetProperty(ref _lastPongText, value);
    }

    public async Task PairPhoneAsync()
    {
        _navigateToSection?.Invoke(NavSection.Home);
        var state = _getLifecycleState();
        if (state is HostLifecycleState.Stopped or HostLifecycleState.BindFailed)
        {
            await _startHostAsync();
        }
        if (_getLifecycleState() == HostLifecycleState.Running)
        {
            StartPairing();
        }
    }

    public string BuildHealthBatteryValueText() => BuildHealthBatteryValueTextCore();
    public string BuildHealthBatterySubtext() => BuildHealthBatterySubtextCore();
    public string BuildHealthDeviceIdentityValueText() => BuildHealthDeviceIdentityValueTextCore();
    public string BuildHealthDeviceIdentitySubtext() => BuildHealthDeviceIdentitySubtextCore();
    public int TrustedCount { get => _trustedCount; private set => SetProperty(ref _trustedCount, value); }
    public int AuthenticatedCount { get => _authenticatedCount; private set => SetProperty(ref _authenticatedCount, value); }

    public DeviceViewItem? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (_suppressNullSelectedDevice && value is null) return;
            if (SetProperty(ref _selectedDevice, value))
            {
                DisconnectDeviceCommand.RaiseCanExecuteChanged();
                RevokeDeviceCommand.RaiseCanExecuteChanged();
                SendPingCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(SelectedDeviceDisplayName));
                OnPropertyChanged(nameof(SelectedDeviceStatusLabel));
                OnPropertyChanged(nameof(SelectedDeviceIsOnline));
                OnPropertyChanged(nameof(SelectedDeviceKindLabel));
                OnPropertyChanged(nameof(DropZoneSubtitle));
                OnPropertyChanged(nameof(DeviceTelemetryForSelectedDevice));
                RefreshDeviceTelemetryPresentation();
                OnPropertyChanged(nameof(DeviceControlsForSelectedDevice));
                RefreshDeviceControlsPresentation();
                RefreshFindPhonePresentation();
                SelectedDeviceChanged?.Invoke(value);
            }
        }
    }

    public string SelectedDeviceDisplayName => _selectedDevice?.DeviceName ?? "No device paired";
    public string SelectedDeviceStatusLabel => _selectedDevice?.FriendlyStatus ?? "Not paired";
    public bool SelectedDeviceIsOnline => _selectedDevice?.IsAuthenticatedOnline == true;
    public string SelectedDeviceKindLabel => _selectedDevice?.DeviceKind ?? "Android";
    public bool HasPairedDevices => TrustedCount > 0;
    public bool HasNoPairedDevices => TrustedCount == 0;
    public string DropZoneSubtitle => SelectedDeviceIsOnline
        ? $"Drop files or folders here to send to {SelectedDeviceDisplayName}"
        : (HasPairedDevices ? $"{SelectedDeviceDisplayName} is offline — connect to share files" : "Pair your phone first to start sharing");

    public string HeroBatteryLabel => BuildHeroBatteryLabel();
    public string HeroChargingLabel => BuildHeroChargingLabel();
    public string HeroDeviceContextLabel => BuildHeroDeviceContextLabel();
    public int? HeroBatteryPercent => ResolveHeroBatteryPercent();
    public double HeroBatteryBarValue => HeroBatteryPercent ?? 0;
    public string HeroBatteryPercentText => HeroBatteryPercent is { } pct ? $"{pct}%" : "—";
    public string HeroBatteryStatusShort => BuildHeroBatteryStatusShort();
    public string HeroChargingCleanLabel => BuildHeroChargingCleanLabel();
    public string HeroNetworkCleanLabel => BuildHeroNetworkCleanLabel();
    public string HeroOsCleanLabel => BuildHeroOsCleanLabel();
    public System.Windows.Media.Brush HeroBatteryRingBrush => BuildHeroBatteryRingBrush();
    public bool HasHeroBatteryLevel => HeroBatteryPercent is not null;
    public bool IsHeroBatteryCharging => ResolveIsHeroBatteryCharging();
    public bool IsHeroBatteryStale => ResolveIsHeroBatteryStale();

    public string HealthBatteryValueText => BuildHealthBatteryValueText();
    public string HealthBatterySubtext => BuildHealthBatterySubtext();
    public string HealthDeviceIdentityValueText => BuildHealthDeviceIdentityValueText();
    public string HealthDeviceIdentitySubtext => BuildHealthDeviceIdentitySubtext();
    public string HealthLinkQualityValueText => SelectedDeviceIsOnline ? "Connected" : (HasPairedDevices ? "Offline" : "—");
    public string HealthLinkQualitySubtext
    {
        get
        {
            if (!HasPairedDevices) return "Unavailable";
            if (!SelectedDeviceIsOnline) return "Disconnected";
            if (_selectedDevice is { } dev && _lastRttMsByDevice.TryGetValue(dev.DeviceId, out var rtt))
            {
                return $"Encrypted WSS · Last ping {rtt} ms";
            }
            return "Encrypted LAN (WSS)";
        }
    }

    public bool DeviceTelemetryForSelectedDevice
    {
        get
        {
            var dev = _selectedDevice;
            if (dev is null) return true;
            return !(_getSettings().DisabledDeviceTelemetryIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true);
        }
        set
        {
            var dev = _selectedDevice;
            if (dev is null) return;
            var disabledList = (_getSettings().DisabledDeviceTelemetryIds ?? []).ToList();
            if (value)
            {
                disabledList.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            else if (!disabledList.Contains(dev.DeviceId, StringComparer.Ordinal))
            {
                disabledList.Add(dev.DeviceId);
            }
            _updateSettings(_getSettings() with { DisabledDeviceTelemetryIds = disabledList });
            _controller.SetDeviceTelemetryEnabledForDevice(dev.DeviceId, value);
            OnPropertyChanged();
            RefreshDeviceTelemetryPresentation();
        }
    }

    private readonly Dictionary<string, long> _lastRttMsByDevice = new(StringComparer.Ordinal);

    private bool CanRefreshDeviceTelemetry()
    {
        var dev = _selectedDevice;
        if (dev is null || !dev.IsAuthenticatedOnline || !DeviceTelemetryForSelectedDevice) return false;
        var snap = _controller.GetDeviceTelemetrySnapshot(dev.DeviceId);
        return snap is null || (snap.SupportedByPeer && !snap.RemoteSharingDisabled);
    }

    private void RefreshDeviceTelemetry()
    {
        var dev = _selectedDevice;
        if (dev is null) return;
        var (sent, msg) = _controller.RequestDeviceTelemetryRefresh(dev.DeviceId);
        if (!string.IsNullOrWhiteSpace(msg))
        {
            _showHomeFeedback?.Invoke(msg, !sent);
        }
    }

    private void OnDeviceTelemetryChanged() =>
        _dispatcher.Invoke(() =>
        {
            UpdateDeviceTelemetrySummariesInPlace();
            RefreshDeviceTelemetryPresentation();
            TelemetryChanged?.Invoke();
        });

    private void OnDeviceControlsChanged() =>
        _dispatcher.Invoke(RefreshDeviceControlsPresentation);

    public void UpdateDeviceTelemetrySummariesInPlace()
    {
        var snaps = _controller.GetDeviceTelemetrySnapshots();
        for (var i = 0; i < Devices.Count; i++)
        {
            var item = Devices[i];
            snaps.TryGetValue(item.DeviceId, out var tSnap);
            var summary = (!item.IsRevoked && tSnap is { WindowsEnabled: true, RemoteSharingDisabled: false, LatestTelemetry: { } info })
                ? BuildCompactTelemetrySummary(info, tSnap)
                : null;
            if (string.Equals(item.TelemetrySummary, summary, StringComparison.Ordinal)) continue;
            var updated = item with { TelemetrySummary = summary };
            var wasSelected = _selectedDevice is { } cur && string.Equals(cur.DeviceId, item.DeviceId, StringComparison.Ordinal);
            _suppressNullSelectedDevice = true;
            try
            {
                Devices[i] = updated;
                var activeIdx = ActiveDevices.IndexOf(item);
                if (activeIdx >= 0)
                {
                    ActiveDevices[activeIdx] = updated;
                }
            }
            finally
            {
                _suppressNullSelectedDevice = false;
            }
            if (wasSelected)
            {
                SelectedDevice = updated;
            }
        }
    }

    public void RefreshDeviceTelemetryPresentation()
    {
        OnPropertyChanged(nameof(HeroBatteryLabel));
        OnPropertyChanged(nameof(HeroChargingLabel));
        OnPropertyChanged(nameof(HeroDeviceContextLabel));
        OnPropertyChanged(nameof(HeroBatteryPercent));
        OnPropertyChanged(nameof(HeroBatteryBarValue));
        OnPropertyChanged(nameof(HeroBatteryPercentText));
        OnPropertyChanged(nameof(HeroBatteryStatusShort));
        OnPropertyChanged(nameof(HeroChargingCleanLabel));
        OnPropertyChanged(nameof(HeroNetworkCleanLabel));
        OnPropertyChanged(nameof(HeroOsCleanLabel));
        OnPropertyChanged(nameof(HeroBatteryRingBrush));
        OnPropertyChanged(nameof(HasHeroBatteryLevel));
        OnPropertyChanged(nameof(IsHeroBatteryCharging));
        OnPropertyChanged(nameof(IsHeroBatteryStale));
        OnPropertyChanged(nameof(HealthBatteryValueText));
        OnPropertyChanged(nameof(HealthBatterySubtext));
        OnPropertyChanged(nameof(HealthDeviceIdentityValueText));
        OnPropertyChanged(nameof(HealthDeviceIdentitySubtext));
        OnPropertyChanged(nameof(HealthLinkQualityValueText));
        OnPropertyChanged(nameof(HealthLinkQualitySubtext));
        TelemetryChanged?.Invoke();
        RefreshDeviceTelemetryCommand.RaiseCanExecuteChanged();
    }

    public CapabilityDescriptor ResolveTelemetryCapability(FeatureCapabilityId id)
    {
        var baseDesc = _capabilityRegistry.Resolve(id, HasPairedDevices, SelectedDeviceIsOnline);
        if (!baseDesc.CanOperate || _selectedDevice is not { } dev)
        {
            return baseDesc;
        }
        var snap = _controller.GetDeviceTelemetrySnapshot(dev.DeviceId);
        if (!DeviceTelemetryForSelectedDevice)
        {
            return baseDesc with
            {
                Availability = CapabilityAvailability.PlannedNotImplemented,
                StatusLabel = "Turned off",
                DetailText = $"Battery & device telemetry is turned off for {dev.DeviceName} in Windows Settings.",
                CanOperate = false
            };
        }
        if (snap is { RemoteSharingDisabled: true })
        {
            return baseDesc with
            {
                Availability = CapabilityAvailability.PermissionRequired,
                StatusLabel = "Off on phone",
                DetailText = $"Battery & device status sharing is turned off on {dev.DeviceName}. Enable it in Nexus Android Privacy settings.",
                CanOperate = false
            };
        }
        if (snap is { SupportedByPeer: false })
        {
            return baseDesc with
            {
                Availability = CapabilityAvailability.PlannedNotImplemented,
                StatusLabel = "Unsupported by phone",
                DetailText = $"Update Nexus on {dev.DeviceName} to support device.info.v1 telemetry.",
                CanOperate = false
            };
        }
        return baseDesc;
    }

    private static string BuildCompactTelemetrySummary(DeviceInfoPayload info, DeviceTelemetryState state)
    {
        var modelLabel = string.IsNullOrWhiteSpace(info.Model) ? info.DeviceName : info.Model!;
        var batteryLabel = info.BatteryPercent is { } pct
            ? $"{pct}%"
            : (info.BatteryPresent == false ? "AC" : "—");
        return state.IsStale && !state.IsConnected
            ? $"{modelLabel} · Android {info.AndroidVersion} · Last known {batteryLabel}"
            : $"{modelLabel} · Android {info.AndroidVersion} · {batteryLabel}";
    }

    public DeviceTelemetryState? SelectedTelemetrySnapshot =>
        _selectedDevice is { } dev ? _controller.GetDeviceTelemetrySnapshot(dev.DeviceId) : null;

    private int? ResolveHeroBatteryPercent()
    {
        if (!HasPairedDevices || _selectedDevice is null || !DeviceTelemetryForSelectedDevice) return null;
        var snap = SelectedTelemetrySnapshot;
        if (snap is { RemoteSharingDisabled: true } || snap?.LatestTelemetry is not { } info) return null;
        if (info.BatteryPresent == false || info.BatteryPercent is not { } pct) return null;
        return Math.Clamp(pct, 0, 100);
    }

    private bool ResolveIsHeroBatteryStale()
    {
        if (ResolveHeroBatteryPercent() is null) return false;
        var snap = SelectedTelemetrySnapshot;
        return snap is { IsStale: true, IsConnected: false };
    }

    private bool ResolveIsHeroBatteryCharging()
    {
        if (ResolveHeroBatteryPercent() is null) return false;
        var snap = SelectedTelemetrySnapshot;
        if (snap is null || !snap.IsConnected || snap.IsStale || snap.RemoteSharingDisabled) return false;
        return string.Equals(snap.LatestTelemetry?.ChargingState, DeviceChargingStates.Charging, StringComparison.Ordinal);
    }

    private string BuildHeroBatteryLabel()
    {
        if (!HasPairedDevices || _selectedDevice is null) return "Battery: —";
        if (!DeviceTelemetryForSelectedDevice) return "Battery: Off";
        var snap = SelectedTelemetrySnapshot;
        if (snap is { RemoteSharingDisabled: true }) return "Battery: Off on phone";
        if (snap?.LatestTelemetry is not { } info)
        {
            return SelectedDeviceIsOnline && snap is { SupportedByPeer: false }
                ? "Battery: Unsupported"
                : "Battery: —";
        }
        if (info.BatteryPresent == false) return "Battery: Not present";
        if (info.BatteryPercent is not { } pct) return "Battery: Unavailable";
        var saver = info.PowerSaveMode == true ? " · Saver" : string.Empty;
        return snap.IsStale && !snap.IsConnected
            ? $"Battery: Offline ({pct}%)"
            : $"Battery: {pct}%{saver}";
    }

    private string BuildHeroChargingLabel()
    {
        if (!HasPairedDevices || _selectedDevice is null || !DeviceTelemetryForSelectedDevice) return "Charging: —";
        var snap = SelectedTelemetrySnapshot;
        if (snap is { RemoteSharingDisabled: true } || snap?.LatestTelemetry is not { } info) return "Charging: —";
        return FormatChargingLabel(info.ChargingState, info.PowerSource, includePrefix: true);
    }

    private string BuildHeroBatteryStatusShort()
    {
        if (!HasPairedDevices || _selectedDevice is null || !SelectedDeviceIsOnline) return "Offline";
        if (!DeviceTelemetryForSelectedDevice) return "Hidden";
        var snap = SelectedTelemetrySnapshot;
        if (snap is { RemoteSharingDisabled: true } || snap?.LatestTelemetry is not { } info) return "Connected";
        return info.ChargingState switch
        {
            DeviceChargingStates.Full => "Charged",
            DeviceChargingStates.Charging => "Charging",
            DeviceChargingStates.Discharging => "On battery",
            _ => "Connected"
        };
    }

    private string BuildHeroChargingCleanLabel()
    {
        if (!HasPairedDevices || _selectedDevice is null || !SelectedDeviceIsOnline) return "Offline";
        if (!DeviceTelemetryForSelectedDevice) return "Hidden";
        var snap = SelectedTelemetrySnapshot;
        if (snap is { RemoteSharingDisabled: true } || snap?.LatestTelemetry is not { } info) return "—";
        return info.ChargingState switch
        {
            DeviceChargingStates.Full => "Fully charged",
            DeviceChargingStates.Charging => "Charging",
            DeviceChargingStates.Discharging => "On battery",
            _ => "—"
        };
    }

    private string BuildHeroNetworkCleanLabel()
    {
        if (!HasPairedDevices || _selectedDevice is null || !SelectedDeviceIsOnline) return "Offline";
        var snap = SelectedTelemetrySnapshot;
        if (snap?.LatestTelemetry is not { } info) return "LAN connected";
        var netLabel = FormatNetworkLabel(info.NetworkTransport);
        return string.IsNullOrEmpty(netLabel) ? "LAN connected" : netLabel;
    }

    private string BuildHeroOsCleanLabel()
    {
        if (!HasPairedDevices || _selectedDevice is null) return "—";
        var snap = SelectedTelemetrySnapshot;
        if (snap?.LatestTelemetry is not { } info || string.IsNullOrWhiteSpace(info.AndroidVersion)) return "Android";
        return $"Android {info.AndroidVersion}";
    }

    private System.Windows.Media.Brush BuildHeroBatteryRingBrush()
    {
        if (!SelectedDeviceIsOnline || HeroBatteryPercent is not { } pct)
        {
            return new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x52, 0x5B, 0x5D));
        }
        if (pct < 15)
        {
            return new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE5, 0x53, 0x4B));
        }
        if (pct < 30)
        {
            return new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0xC5, 0x42));
        }
        return new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x25, 0xD3, 0x66));
    }

    private string BuildHeroDeviceContextLabel()
    {
        if (!HasPairedDevices || _selectedDevice is null) return "Telemetry unavailable";
        if (!DeviceTelemetryForSelectedDevice) return "Hidden on this PC";
        var snap = SelectedTelemetrySnapshot;
        if (snap is { RemoteSharingDisabled: true }) return "Sharing off on phone";
        if (SelectedDeviceIsOnline && snap is { SupportedByPeer: false }) return "Telemetry unavailable (update Android app)";
        if (snap?.LatestTelemetry is not { } info)
        {
            return SelectedDeviceIsOnline ? "Waiting for phone telemetry..." : "Offline";
        }
        var parts = new List<string> { $"Android {info.AndroidVersion}" };
        var netLabel = FormatNetworkLabel(info.NetworkTransport);
        if (!string.IsNullOrEmpty(netLabel)) parts.Add(netLabel);
        if (snap.IsStale && !snap.IsConnected && snap.LastReceivedAtUtc is { } lastAt)
        {
            parts.Add($"Last known {lastAt.ToLocalTime():t}");
        }
        return string.Join(" · ", parts);
    }

    private double _homeMediaVolumePercent;
    private double _homeBrightnessPercent;
    private bool _isVolumeDragging;
    private bool _isBrightnessDragging;
    private bool _isPhoneControlsHighlighted;
    private CancellationTokenSource? _phoneControlsHighlightCts;

    public bool IsPhoneControlsHighlighted
    {
        get => _isPhoneControlsHighlighted;
        private set => SetProperty(ref _isPhoneControlsHighlighted, value);
    }

    private void OpenPhoneControls()
    {
        _navigateToSection?.Invoke(NavSection.Home);
        if (_selectedDevice is { IsAuthenticatedOnline: true } dev)
        {
            if (!DeviceControlsForSelectedDevice && SelectedDeviceControlsSnapshot?.SupportedByPeer == true)
            {
                EnableDeviceControlsQuick();
            }
            else
            {
                _controller.RequestDeviceControlsRefresh(dev.DeviceId);
            }
            _showHomeFeedback?.Invoke("Phone controls panel is active on the right column.", false);
        }
        else
        {
            _showHomeFeedback?.Invoke("Connect your Android phone first to control volume, brightness, DND, or torch.", true);
        }

        _phoneControlsHighlightCts?.Cancel();
        _phoneControlsHighlightCts?.Dispose();
        _phoneControlsHighlightCts = new CancellationTokenSource();
        var ct = _phoneControlsHighlightCts.Token;
        IsPhoneControlsHighlighted = true;
        _ = Task.Delay(1800, ct).ContinueWith(_ =>
        {
            if (!ct.IsCancellationRequested)
            {
                _dispatcher.Invoke(() => IsPhoneControlsHighlighted = false);
            }
        }, TaskScheduler.Default);
    }

    private DeviceFindPhoneState? ActiveFindPhoneSnapshot =>
        _selectedDevice is { } dev ? _controller.GetFindPhoneSnapshot(dev.DeviceId) : null;

    public bool CanTriggerFindPhone =>
        _selectedDevice is { IsAuthenticatedOnline: true } &&
        ActiveFindPhoneSnapshot is { IsSupported: true, EnabledForHost: true, IsBusy: false };

    public bool FindPhoneIsRinging => ActiveFindPhoneSnapshot?.IsRinging == true;

    public string FindPhoneTileLabel => FindPhoneIsRinging
        ? $"Stop ({ActiveFindPhoneSnapshot?.RemainingSeconds ?? 0}s)"
        : "Find phone";

    public string FindPhoneActionButtonLabel => FindPhoneIsRinging ? "Stop ringing" : "Ring device";

    public string FindPhoneToolTip =>
        _selectedDevice is not { IsAuthenticatedOnline: true }
            ? "Connect your phone to ring it remotely."
            : ActiveFindPhoneSnapshot is { IsSupported: false }
                ? "Update Nexus on your phone to use Find My Phone."
                : ActiveFindPhoneSnapshot is { EnabledForHost: false }
                    ? "Disabled on phone settings for this PC."
                    : FindPhoneIsRinging
                        ? "Phone alarm is ringing. Click to stop."
                        : "Ring phone at alarm volume even when on silent.";

    private void OnFindPhoneStateChanged() =>
        _dispatcher.Invoke(RefreshFindPhonePresentation);

    public void RefreshFindPhonePresentation()
    {
        OnPropertyChanged(nameof(CanTriggerFindPhone));
        OnPropertyChanged(nameof(FindPhoneIsRinging));
        OnPropertyChanged(nameof(FindPhoneTileLabel));
        OnPropertyChanged(nameof(FindPhoneActionButtonLabel));
        OnPropertyChanged(nameof(FindPhoneToolTip));
        TriggerFindPhoneCommand.RaiseCanExecuteChanged();
    }

    private void TriggerFindPhone()
    {
        if (_selectedDevice is not { IsAuthenticatedOnline: true } dev) return;
        var shouldStart = !FindPhoneIsRinging;
        var (sent, msg) = shouldStart
            ? _controller.TriggerFindPhoneRing(dev.DeviceId, durationSeconds: 60, flashTorch: true)
            : _controller.StopFindPhoneRing(dev.DeviceId);
        _showHomeFeedback?.Invoke(msg, !sent);
        RefreshFindPhonePresentation();
    }
    private DateTimeOffset _suppressVolumeEchoUntilUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _suppressBrightnessEchoUntilUtc = DateTimeOffset.MinValue;
    private int? _pendingVolumeTargetPercent;
    private int? _pendingBrightnessTargetPercent;
    private System.Threading.Timer? _volumeDebounceTimer;
    private System.Threading.Timer? _brightnessDebounceTimer;

    public bool DeviceControlsForSelectedDevice
    {
        get
        {
            var dev = _selectedDevice;
            if (dev is null) return false;
            return _getSettings().DeviceControlsDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
        }
        set
        {
            var dev = _selectedDevice;
            if (dev is null) return;
            var list = (_getSettings().DeviceControlsDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            _updateSettings(_getSettings() with { DeviceControlsDeviceIds = list });
            _controller.SetDeviceControlsEnabledForDevice(dev.DeviceId, value);
            OnPropertyChanged();
            RefreshDeviceControlsPresentation();
        }
    }

    private DeviceControlsSnapshot? SelectedDeviceControlsSnapshot =>
        _selectedDevice is { } dev ? _controller.GetDeviceControlSnapshot(dev.DeviceId) : null;

    private DeviceControlsStatePayload? ActivePhoneControlsState
    {
        get
        {
            if (!HasPairedDevices || _selectedDevice is not { IsAuthenticatedOnline: true }) return null;
            if (!DeviceControlsForSelectedDevice) return null;
            var snap = SelectedDeviceControlsSnapshot;
            if (snap is null || !snap.IsConnected || !snap.SupportedByPeer) return null;
            if (snap.RemoteStatus is { } rs &&
                !string.Equals(rs.Status, DeviceControlsSharingStatuses.Enabled, StringComparison.Ordinal))
            {
                return null;
            }
            return snap.LatestState;
        }
    }

    public bool CanOfferQuickEnableDeviceControls =>
        HasPairedDevices &&
        SelectedDeviceIsOnline &&
        !DeviceControlsForSelectedDevice &&
        (SelectedDeviceControlsSnapshot is null || SelectedDeviceControlsSnapshot.SupportedByPeer);

    public bool CanRefreshPhoneControls =>
        _selectedDevice is { IsAuthenticatedOnline: true } &&
        DeviceControlsForSelectedDevice &&
        SelectedDeviceControlsSnapshot is { SupportedByPeer: true };

    public bool CanOperatePhoneControls => ActivePhoneControlsState is not null;
    public bool CanAdjustPhoneVolume => ActivePhoneControlsState is not null;
    public bool CanAdjustPhoneBrightness => ActivePhoneControlsState is { BrightnessWritable: true };
    public bool CanTogglePhoneAudioRoute => ActivePhoneControlsState is { InCallRoutingSupported: true };
    public bool CanTogglePhoneTorch => ActivePhoneControlsState is { TorchSupported: true, TorchAvailable: true };

    public string PhoneControlsBadgeText
    {
        get
        {
            if (!HasPairedDevices || _selectedDevice is null) return "Not paired";
            if (!SelectedDeviceIsOnline) return "Offline";
            if (!DeviceControlsForSelectedDevice) return "Off";
            var snap = SelectedDeviceControlsSnapshot;
            if (snap is { SupportedByPeer: false }) return "Unsupported";
            if (snap?.RemoteStatus is { } rs &&
                !string.Equals(rs.Status, DeviceControlsSharingStatuses.Enabled, StringComparison.Ordinal))
            {
                return "Off on phone";
            }
            return ActivePhoneControlsState is not null ? "Live" : "Syncing";
        }
    }

    public double HomeMediaVolumePercent
    {
        get => _homeMediaVolumePercent;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 0, 100);
            if (Math.Abs(_homeMediaVolumePercent - clamped) < 0.01) return;
            _homeMediaVolumePercent = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HomeMediaVolumeLabel));
            if (CanAdjustPhoneVolume)
            {
                ScheduleVolumeDispatch((int)clamped);
            }
        }
    }

    public double HomeBrightnessPercent
    {
        get => _homeBrightnessPercent;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 0, 100);
            if (Math.Abs(_homeBrightnessPercent - clamped) < 0.01) return;
            _homeBrightnessPercent = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HomeBrightnessLabel));
            if (CanAdjustPhoneBrightness)
            {
                ScheduleBrightnessDispatch((int)clamped);
            }
        }
    }

    public string HomeMediaVolumeLabel
    {
        get
        {
            var st = ActivePhoneControlsState;
            if (st is null) return "—";
            return st.MediaMuted || (int)_homeMediaVolumePercent == 0
                ? "Muted"
                : $"{(int)_homeMediaVolumePercent}%";
        }
    }

    public string HomeBrightnessLabel
    {
        get
        {
            var st = ActivePhoneControlsState;
            if (st is null) return "—";
            if (!st.BrightnessWritable) return "Permission req.";
            var pctText = $"{(int)_homeBrightnessPercent}%";
            return st.BrightnessAuto == true ? $"{pctText} · Auto" : pctText;
        }
    }

    public string HomeAudioRouteLabel
    {
        get
        {
            var st = ActivePhoneControlsState;
            if (st is null) return DeviceControlsForSelectedDevice ? "Unavailable" : "Turned off";
            var label = st.AudioRoute switch
            {
                DeviceAudioRoutes.Speaker => "Phone speaker",
                DeviceAudioRoutes.Bluetooth => "Bluetooth audio",
                DeviceAudioRoutes.WiredHeadset => "Wired headset",
                DeviceAudioRoutes.UsbAudio => "USB audio",
                DeviceAudioRoutes.Earpiece => "Earpiece",
                _ => "Unknown"
            };
            return st.InCallRoutingSupported ? $"{label} · Call" : label;
        }
    }

    public string HomeAudioRouteTooltip
    {
        get
        {
            var st = ActivePhoneControlsState;
            if (st is null) return "Enable Phone controls to view active Android audio output.";
            return st.InCallRoutingSupported
                ? "Active call detected: click to toggle speakerphone vs headset/earpiece."
                : "Shows current Android audio output route. Android restricts non-call output switching to the OS media switcher.";
        }
    }

    public bool HomeDndEnabled => ActivePhoneControlsState?.DndEnabled == true;
    public string HomeDndLabel
    {
        get
        {
            var st = ActivePhoneControlsState;
            if (st is null) return DeviceControlsForSelectedDevice ? "Unavailable" : "Turned off";
            if (!st.DndAccessGranted) return "Permission req.";
            return st.DndEnabled ? "On" : "Off";
        }
    }

    public bool HomeTorchEnabled => ActivePhoneControlsState?.TorchEnabled == true;
    public string HomeTorchLabel
    {
        get
        {
            var st = ActivePhoneControlsState;
            if (st is null) return DeviceControlsForSelectedDevice ? "Unavailable" : "Turned off";
            if (!st.TorchSupported) return "Unsupported";
            if (!st.TorchAvailable) return "Camera in use";
            return st.TorchEnabled ? "On" : "Off";
        }
    }

    public bool IsPhoneRingNormal =>
        string.Equals(ActivePhoneControlsState?.RingMode, DeviceRingModes.Normal, StringComparison.Ordinal);
    public bool IsPhoneRingVibrate =>
        string.Equals(ActivePhoneControlsState?.RingMode, DeviceRingModes.Vibrate, StringComparison.Ordinal);
    public bool IsPhoneRingSilent =>
        string.Equals(ActivePhoneControlsState?.RingMode, DeviceRingModes.Silent, StringComparison.Ordinal);

    public string HomeRingModeLabel
    {
        get
        {
            var st = ActivePhoneControlsState;
            if (st is null) return DeviceControlsForSelectedDevice ? "Unavailable" : "Turned off";
            return st.RingMode switch
            {
                DeviceRingModes.Normal => "Sound",
                DeviceRingModes.Vibrate => "Vibrate",
                DeviceRingModes.Silent => "Silent",
                _ => "Unknown"
            };
        }
    }

    public string PhoneControlsFooterText
    {
        get
        {
            var fb = SelectedDeviceControlsSnapshot?.LastCommandFeedback;
            if (fb is { IsError: true } &&
                !string.IsNullOrWhiteSpace(fb.Message) &&
                DateTimeOffset.UtcNow - fb.OccurredAtUtc <= TimeSpan.FromSeconds(6))
            {
                return fb.Message;
            }
            if (!HasPairedDevices || _selectedDevice is null)
            {
                return "Pair your phone to adjust volume, brightness, Do Not Disturb, torch, and ring mode.";
            }
            if (!SelectedDeviceIsOnline)
            {
                return $"Connect {_selectedDevice.DeviceName} over LAN to unlock live phone controls.";
            }
            if (!DeviceControlsForSelectedDevice)
            {
                return $"Click Enable to control {_selectedDevice.DeviceName}'s volume, brightness, DND, torch, and ring mode.";
            }
            var snap = SelectedDeviceControlsSnapshot;
            if (snap is { SupportedByPeer: false })
            {
                return $"Update Nexus on {_selectedDevice.DeviceName} to support device.controls.v1.";
            }
            if (snap?.RemoteStatus is { } rs &&
                !string.Equals(rs.Status, DeviceControlsSharingStatuses.Enabled, StringComparison.Ordinal))
            {
                return $"Enable Share phone controls in Nexus on {_selectedDevice.DeviceName}.";
            }
            if (snap?.LatestState is { } st && (!st.BrightnessWritable || !st.DndAccessGranted))
            {
                return "Some controls need Modify system settings or Do Not Disturb access in Nexus on your phone.";
            }
            return "Live Android public APIs active (non-call audio route is read-only per Android OS).";
        }
    }

    public void SetVolumeDragging(bool dragging)
    {
        _isVolumeDragging = dragging;
        if (!dragging && _pendingVolumeTargetPercent is { } target)
        {
            _pendingVolumeTargetPercent = null;
            _volumeDebounceTimer?.Dispose();
            _volumeDebounceTimer = null;
            DispatchDeviceControlCommand(DeviceControlTargets.MediaVolume, DeviceControlActions.SetPercent, intValue: target);
        }
    }

    public void SetBrightnessDragging(bool dragging)
    {
        _isBrightnessDragging = dragging;
        if (!dragging && _pendingBrightnessTargetPercent is { } target)
        {
            _pendingBrightnessTargetPercent = null;
            _brightnessDebounceTimer?.Dispose();
            _brightnessDebounceTimer = null;
            DispatchDeviceControlCommand(DeviceControlTargets.Brightness, DeviceControlActions.SetPercent, intValue: target);
        }
    }

    private void ScheduleVolumeDispatch(int targetPercent)
    {
        _pendingVolumeTargetPercent = targetPercent;
        _suppressVolumeEchoUntilUtc = DateTimeOffset.UtcNow.AddMilliseconds(600);
        _volumeDebounceTimer?.Dispose();
        _volumeDebounceTimer = new System.Threading.Timer(_ =>
        {
            if (_disposed) return;
            _dispatcher.Invoke(() =>
            {
                if (_disposed || _isVolumeDragging) return;
                if (_pendingVolumeTargetPercent is { } pending)
                {
                    _pendingVolumeTargetPercent = null;
                    DispatchDeviceControlCommand(DeviceControlTargets.MediaVolume, DeviceControlActions.SetPercent, intValue: pending);
                }
            });
        }, null, 120, System.Threading.Timeout.Infinite);
    }

    private void ScheduleBrightnessDispatch(int targetPercent)
    {
        _pendingBrightnessTargetPercent = targetPercent;
        _suppressBrightnessEchoUntilUtc = DateTimeOffset.UtcNow.AddMilliseconds(600);
        _brightnessDebounceTimer?.Dispose();
        _brightnessDebounceTimer = new System.Threading.Timer(_ =>
        {
            if (_disposed) return;
            _dispatcher.Invoke(() =>
            {
                if (_disposed || _isBrightnessDragging) return;
                if (_pendingBrightnessTargetPercent is { } pending)
                {
                    _pendingBrightnessTargetPercent = null;
                    DispatchDeviceControlCommand(DeviceControlTargets.Brightness, DeviceControlActions.SetPercent, intValue: pending);
                }
            });
        }, null, 120, System.Threading.Timeout.Infinite);
    }

    private void EnableDeviceControlsQuick()
    {
        if (!DeviceControlsForSelectedDevice)
        {
            DeviceControlsForSelectedDevice = true;
        }
    }

    private void RefreshPhoneControlsState()
    {
        var dev = _selectedDevice;
        if (dev is null) return;
        var (sent, msg) = _controller.RequestDeviceControlsRefresh(dev.DeviceId);
        if (!sent && !string.IsNullOrWhiteSpace(msg))
        {
            _showHomeFeedback?.Invoke(msg, true);
        }
    }

    private void DispatchDeviceControlCommand(
        string target,
        string action,
        int? intValue = null,
        bool? boolValue = null,
        string? modeValue = null)
    {
        var dev = _selectedDevice;
        if (dev is null) return;
        var (sent, err) = _controller.SendDeviceControlCommand(dev.DeviceId, target, action, intValue, boolValue, modeValue);
        if (!sent && !string.IsNullOrWhiteSpace(err))
        {
            _showHomeFeedback?.Invoke(err, true);
        }
    }

    public void RefreshDeviceControlsPresentation()
    {
        var st = ActivePhoneControlsState;
        var now = DateTimeOffset.UtcNow;
        if (st is null)
        {
            if (!_isVolumeDragging)
            {
                _homeMediaVolumePercent = 0;
                OnPropertyChanged(nameof(HomeMediaVolumePercent));
            }
            if (!_isBrightnessDragging)
            {
                _homeBrightnessPercent = 0;
                OnPropertyChanged(nameof(HomeBrightnessPercent));
            }
        }
        else
        {
            if (!_isVolumeDragging && now >= _suppressVolumeEchoUntilUtc && st.MediaVolumeMax > 0)
            {
                var pct = Math.Clamp(Math.Round((st.MediaVolume * 100.0) / st.MediaVolumeMax), 0, 100);
                if (Math.Abs(_homeMediaVolumePercent - pct) >= 0.5)
                {
                    _homeMediaVolumePercent = pct;
                    OnPropertyChanged(nameof(HomeMediaVolumePercent));
                }
            }
            if (!_isBrightnessDragging && now >= _suppressBrightnessEchoUntilUtc && st.BrightnessPercent is { } bp)
            {
                var clamped = Math.Clamp((double)bp, 0, 100);
                if (Math.Abs(_homeBrightnessPercent - clamped) >= 0.5)
                {
                    _homeBrightnessPercent = clamped;
                    OnPropertyChanged(nameof(HomeBrightnessPercent));
                }
            }
        }

        OnPropertyChanged(nameof(CanOfferQuickEnableDeviceControls));
        OnPropertyChanged(nameof(CanRefreshPhoneControls));
        OnPropertyChanged(nameof(CanOperatePhoneControls));
        OnPropertyChanged(nameof(CanAdjustPhoneVolume));
        OnPropertyChanged(nameof(CanAdjustPhoneBrightness));
        OnPropertyChanged(nameof(CanTogglePhoneAudioRoute));
        OnPropertyChanged(nameof(CanTogglePhoneTorch));
        OnPropertyChanged(nameof(PhoneControlsBadgeText));
        OnPropertyChanged(nameof(HomeMediaVolumeLabel));
        OnPropertyChanged(nameof(HomeBrightnessLabel));
        OnPropertyChanged(nameof(HomeAudioRouteLabel));
        OnPropertyChanged(nameof(HomeAudioRouteTooltip));
        OnPropertyChanged(nameof(HomeDndEnabled));
        OnPropertyChanged(nameof(HomeDndLabel));
        OnPropertyChanged(nameof(HomeTorchEnabled));
        OnPropertyChanged(nameof(HomeTorchLabel));
        OnPropertyChanged(nameof(HomeRingModeLabel));
        OnPropertyChanged(nameof(IsPhoneRingNormal));
        OnPropertyChanged(nameof(IsPhoneRingVibrate));
        OnPropertyChanged(nameof(IsPhoneRingSilent));
        OnPropertyChanged(nameof(PhoneControlsFooterText));

        EnablePhoneControlsCommand.RaiseCanExecuteChanged();
        RefreshPhoneControlsCommand.RaiseCanExecuteChanged();
        TogglePhoneAudioRouteCommand.RaiseCanExecuteChanged();
        TogglePhoneDndCommand.RaiseCanExecuteChanged();
        TogglePhoneTorchCommand.RaiseCanExecuteChanged();
        CyclePhoneRingModeCommand.RaiseCanExecuteChanged();
        SetPhoneRingModeCommand.RaiseCanExecuteChanged();
        _refreshAudioBridgeCanExecute?.Invoke();
    }

    private string BuildHealthBatteryValueTextCore()
    {
        if (!HasPairedDevices || _selectedDevice is null || !DeviceTelemetryForSelectedDevice) return "—";
        var snap = SelectedTelemetrySnapshot;
        if (snap is { RemoteSharingDisabled: true } || snap?.LatestTelemetry is not { } info) return "—";
        if (info.BatteryPresent == false) return "Not present";
        return info.BatteryHealth switch
        {
            DeviceBatteryHealthStates.Good => "Good",
            DeviceBatteryHealthStates.Overheat => "Overheat",
            DeviceBatteryHealthStates.Dead => "Replace",
            DeviceBatteryHealthStates.OverVoltage => "Over-voltage",
            DeviceBatteryHealthStates.UnspecifiedFailure => "Fault",
            DeviceBatteryHealthStates.Cold => "Cold",
            _ => "Unknown"
        };
    }

    private string BuildHealthBatterySubtextCore()
    {
        if (!HasPairedDevices || _selectedDevice is null) return "Pair a phone to view battery health";
        if (!DeviceTelemetryForSelectedDevice) return "Turned off in Windows settings";
        var snap = SelectedTelemetrySnapshot;
        if (snap is { RemoteSharingDisabled: true }) return "Turned off on phone";
        if (snap?.LatestTelemetry is not { } info) return "Unavailable";
        var parts = new List<string>();
        if (info.BatteryTemperatureCelsius is { } temp) parts.Add($"{temp:F1} °C");
        if (info.PowerSaveMode is { } saver) parts.Add(saver ? "Power saver on" : "Power saver off");
        parts.Add("OEM wear % unavailable on Android");
        return string.Join(" · ", parts);
    }

    private string BuildHealthDeviceIdentityValueTextCore()
    {
        if (!HasPairedDevices || _selectedDevice is null) return "—";
        var snap = SelectedTelemetrySnapshot;
        if (!DeviceTelemetryForSelectedDevice || snap is { RemoteSharingDisabled: true }) return _selectedDevice.DeviceName;
        if (snap?.LatestTelemetry is not { } info) return _selectedDevice.DeviceName;
        if (string.IsNullOrWhiteSpace(info.Manufacturer) && string.IsNullOrWhiteSpace(info.Model)) return info.DeviceName;
        return $"{info.Manufacturer} {info.Model}".Trim();
    }

    private string BuildHealthDeviceIdentitySubtextCore()
    {
        if (!HasPairedDevices || _selectedDevice is null) return "Unavailable";
        if (!DeviceTelemetryForSelectedDevice) return "Turned off in Windows settings";
        var snap = SelectedTelemetrySnapshot;
        if (snap is { RemoteSharingDisabled: true }) return "Turned off on phone";
        if (snap?.LatestTelemetry is not { } info) return SelectedDeviceIsOnline ? "Waiting for snapshot..." : "Offline";
        var parts = new List<string> { $"Android {info.AndroidVersion} (API {info.SdkInt})" };
        if (FormatNetworkLabel(info.NetworkTransport) is { } net) parts.Add(net);
        if (snap.LastReceivedAtUtc is { } lastAt)
        {
            parts.Add(snap.IsStale && !snap.IsConnected
                ? $"Last known {lastAt.ToLocalTime():t}"
                : $"Updated {lastAt.ToLocalTime():T}");
        }
        return string.Join(" · ", parts);
    }

    private static string FormatChargingLabel(string chargingState, string powerSource, bool includePrefix)
    {
        var sourceSuffix = powerSource switch
        {
            DevicePowerSources.Ac => " (AC)",
            DevicePowerSources.Usb => " (USB)",
            DevicePowerSources.Wireless => " (Wireless)",
            DevicePowerSources.Dock => " (Dock)",
            _ => string.Empty
        };
        return chargingState switch
        {
            DeviceChargingStates.Charging => $"Charging{sourceSuffix}",
            DeviceChargingStates.Full => $"Full{sourceSuffix}",
            DeviceChargingStates.Discharging => includePrefix ? "Discharging" : "Battery",
            DeviceChargingStates.NotCharging => $"Plugged{sourceSuffix} · Not charging",
            _ => includePrefix ? "Charging: Unknown" : "Unknown"
        };
    }

    private static string? FormatNetworkLabel(string? transport) => transport switch
    {
        DeviceNetworkTransports.Wifi => "Wi-Fi",
        DeviceNetworkTransports.Cellular => "Mobile data",
        DeviceNetworkTransports.Ethernet => "Ethernet",
        DeviceNetworkTransports.Other => "Network active",
        DeviceNetworkTransports.None => "No network",
        _ => null
    };


    public string LastPingStatus
    {
        get => _lastPingStatus;
        private set => SetProperty(ref _lastPingStatus, value);
    }

    private string _lastPingStatus = "No ping sent yet";

    public bool IsPairingVisible { get => _isPairingVisible; private set => SetProperty(ref _isPairingVisible, value); }
    public BitmapImage? PairingQrImage { get => _pairingQrImage; private set => SetProperty(ref _pairingQrImage, value); }
    public string PairingCountdownText { get => _pairingCountdownText; private set => SetProperty(ref _pairingCountdownText, value); }
    public string PairingStatusText { get => _pairingStatusText; private set => SetProperty(ref _pairingStatusText, value); }
    public PendingApprovalRequest? PendingApproval
    {
        get => _pendingApproval;
        private set
        {
            if (SetProperty(ref _pendingApproval, value))
            {
                OnPropertyChanged(nameof(HasPendingApproval));
                ApprovePairingCommand.RaiseCanExecuteChanged();
                RejectPairingCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasPendingApproval => _pendingApproval is not null;

    private void StartPairing()
    {
        var payload = _controller.CreatePairingSession(out var err);
        if (payload is null)
        {
            PairingStatusText = err ?? "Could not start pairing.";
            return;
        }

        var json = JsonSerializer.Serialize(payload, ProtocolJson.Options);
        PairingQrImage = _qrRenderer(json);
        _activePairingId = payload.PairingId;
        _pairingExpiresAtUtc = payload.ExpiresAtUtc;
        IsPairingVisible = true;
        PairingStatusText = "Scan QR with Nexus Android app. Waiting for pairing request...";
        UpdateCountdownDisplay();
        CancelPairingCommand.RaiseCanExecuteChanged();
    }

    public void CancelPairing()
    {
        _controller.CancelPairing();
        ClearPairingUi("Pairing cancelled.");
    }

    private void ApprovePendingPairing()
    {
        var req = _pendingApproval;
        if (req is null) return;
        _controller.ApprovePairing(req.PairingId);
        PendingApproval = null;
        PairingStatusText = $"Approved {req.DeviceName}; completing cryptographic commit...";
        _showHomeFeedback?.Invoke($"Paired {req.DeviceName}.", false);
    }

    private void RejectPendingPairing()
    {
        var req = _pendingApproval;
        if (req is null) return;
        _controller.RejectPairing(req.PairingId);
        PendingApproval = null;
        ClearPairingUi($"Rejected pairing for {req.DeviceName}.");
    }

    private async Task DisconnectSelectedDeviceAsync()
    {
        var item = _selectedDevice;
        if (item is null || !item.IsAuthenticatedOnline) return;
        _setIsTransitioning?.Invoke(true);
        DisconnectDeviceCommand.RaiseCanExecuteChanged();
        try
        {
            var outcome = await _controller.DisconnectDeviceAsync(item.DeviceId);
            LastPingStatus = outcome.Message;
            RefreshDevices();
        }
        finally
        {
            _setIsTransitioning?.Invoke(false);
            DisconnectDeviceCommand.RaiseCanExecuteChanged();
        }
    }

    private void RevokeDevice(DeviceViewItem? item)
    {
        if (item is null || item.IsRevoked) return;
        if (!_confirmRevoke(item.DeviceName)) return;
        var current = _getSettings();
        var updated = current;
        var settingsChanged = false;
        var notifList = current.NotificationMirrorDeviceIds?.ToList();
        if (notifList is not null && notifList.RemoveAll(id => string.Equals(id, item.DeviceId, StringComparison.Ordinal)) > 0)
        {
            updated = updated with { NotificationMirrorDeviceIds = notifList };
            settingsChanged = true;
        }
        var disabledTelemetry = current.DisabledDeviceTelemetryIds?.ToList();
        if (disabledTelemetry is not null && disabledTelemetry.RemoveAll(id => string.Equals(id, item.DeviceId, StringComparison.Ordinal)) > 0)
        {
            updated = updated with { DisabledDeviceTelemetryIds = disabledTelemetry };
            settingsChanged = true;
        }
        var mediaList = current.MediaControlDeviceIds?.ToList();
        if (mediaList is not null && mediaList.RemoveAll(id => string.Equals(id, item.DeviceId, StringComparison.Ordinal)) > 0)
        {
            updated = updated with { MediaControlDeviceIds = mediaList };
            settingsChanged = true;
        }
        var controlsList = current.DeviceControlsDeviceIds?.ToList();
        if (controlsList is not null && controlsList.RemoveAll(id => string.Equals(id, item.DeviceId, StringComparison.Ordinal)) > 0)
        {
            updated = updated with { DeviceControlsDeviceIds = controlsList };
            settingsChanged = true;
        }
        var pcRemoteList = current.PcRemoteDeviceIds?.ToList();
        if (pcRemoteList is not null && pcRemoteList.RemoveAll(id => string.Equals(id, item.DeviceId, StringComparison.Ordinal)) > 0)
        {
            updated = updated with { PcRemoteDeviceIds = pcRemoteList };
            settingsChanged = true;
        }
        var pcRemotePowerDisabled = current.PcRemotePowerDisabledDeviceIds?.ToList();
        if (pcRemotePowerDisabled is not null && pcRemotePowerDisabled.RemoveAll(id => string.Equals(id, item.DeviceId, StringComparison.Ordinal)) > 0)
        {
            updated = updated with { PcRemotePowerDisabledDeviceIds = pcRemotePowerDisabled };
            settingsChanged = true;
        }
        var callsList = current.CallsDeviceIds?.ToList();
        if (callsList is not null && callsList.RemoveAll(id => string.Equals(id, item.DeviceId, StringComparison.Ordinal)) > 0)
        {
            updated = updated with { CallsDeviceIds = callsList };
            settingsChanged = true;
        }
        if (settingsChanged)
        {
            _updateSettings(updated);
        }
        _controller.RevokeDevice(item.DeviceId);
        RefreshDevices();
        RefreshDeviceTelemetryPresentation();
        RefreshDeviceControlsPresentation();
        RefreshFindPhonePresentation();
        DeviceRevoked?.Invoke(item.DeviceId);
    }

    private void SendPing()
    {
        var dev = _selectedDevice;
        if (dev is null) return;
        var ok = _controller.SendPing(dev.DeviceId);
        LastPingStatus = ok ? $"Ping queued to {dev.DeviceName}..." : $"Ping failed: {dev.DeviceName} is offline.";
    }

    private void OnDevicesChanged() =>
        _dispatcher.Invoke(RefreshDevices);

    private void OnPairingApprovalRequested(PendingApprovalRequest req) =>
        _dispatcher.Invoke(() =>
        {
            if (!_isPairingVisible || !string.Equals(_activePairingId, req.PairingId, StringComparison.Ordinal))
            {
                return;
            }
            PendingApproval = req;
        });

    private void OnPairingStateChanged(PairingLifecycleEvent evt) =>
        _dispatcher.Invoke(() =>
        {
            if (!string.Equals(_activePairingId, evt.PairingId, StringComparison.Ordinal))
            {
                return;
            }

            if (evt.Status == "Closed")
            {
                ClearPairingUi("Pairing session finished or closed.");
                RefreshDevices();
            }
        });

    private void OnPongReceived(string deviceId, long rttMs) =>
        _dispatcher.Invoke(() =>
        {
            _lastRttMsByDevice[deviceId] = rttMs;
            LastPingStatus = $"Pong from {deviceId[..Math.Min(14, deviceId.Length)]}... — RTT: {rttMs} ms";
            if (_selectedDevice is { } dev && string.Equals(dev.DeviceId, deviceId, StringComparison.Ordinal))
            {
                OnPropertyChanged(nameof(HealthLinkQualitySubtext));
            }
        });

    public void RefreshDevices()
    {
        var trusted = _controller.ListTrustedDevices();
        var activeSessions = _controller.GetAuthenticatedSessions();
        var onlineIds = activeSessions.Select(s => s.DeviceId).ToHashSet(StringComparer.Ordinal);
        var telemetrySnaps = _controller.GetDeviceTelemetrySnapshots();

        var selectedId = _selectedDevice?.DeviceId;
        Devices.Clear();
        ActiveDevices.Clear();

        foreach (var d in trusted)
        {
            var isRevoked = d.RevokedAtUtc is not null;
            var isOnline = !isRevoked && onlineIds.Contains(d.DeviceId);
            var status = isRevoked
                ? "Revoked"
                : (isOnline ? "Authenticated (Online)" : "Trusted (Offline)");

            telemetrySnaps.TryGetValue(d.DeviceId, out var tSnap);
            var telemetrySummary = (!isRevoked && tSnap is { WindowsEnabled: true, RemoteSharingDisabled: false, LatestTelemetry: { } info })
                ? BuildCompactTelemetrySummary(info, tSnap)
                : null;

            var viewItem = new DeviceViewItem(
                d.DeviceId,
                d.DeviceName,
                d.DeviceKind,
                status,
                isOnline,
                isRevoked,
                d.LastSeenAtUtc.ToLocalTime().ToString("g"),
                telemetrySummary);

            Devices.Add(viewItem);
            if (!isRevoked)
            {
                ActiveDevices.Add(viewItem);
            }
        }

        TrustedCount = trusted.Count(d => d.RevokedAtUtc is null);
        AuthenticatedCount = activeSessions.Select(s => s.DeviceId).Distinct(StringComparer.Ordinal).Count();
        OnPropertyChanged(nameof(HasPairedDevices));
        OnPropertyChanged(nameof(HasNoPairedDevices));
        OnPropertyChanged(nameof(DropZoneSubtitle));
        SelectedDevice = selectedId is not null
            ? ActiveDevices.FirstOrDefault(x => x.DeviceId == selectedId) ?? ActiveDevices.FirstOrDefault()
            : ActiveDevices.FirstOrDefault();
        RefreshDeviceTelemetryPresentation();
        DevicesRefreshed?.Invoke(onlineIds);
    }

    public void UpdateCountdownTick()
    {
        if (_disposed || !_isPairingVisible || _pairingExpiresAtUtc is null) return;
        _dispatcher.Invoke(UpdateCountdownDisplay);
    }

    private void UpdateCountdownDisplay()
    {
        if (!_isPairingVisible || _pairingExpiresAtUtc is null) return;
        var remaining = _pairingExpiresAtUtc.Value - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            ClearPairingUi("Pairing session expired.");
            return;
        }
        PairingCountdownText = $"Expires in {(int)remaining.TotalMinutes:D2}:{remaining.Seconds:D2}";
    }

    public void ClearPairingUi(string? statusMessage = null)
    {
        IsPairingVisible = false;
        PairingQrImage = null;
        _activePairingId = string.Empty;
        _pairingExpiresAtUtc = null;
        PairingCountdownText = string.Empty;
        PendingApproval = null;
        if (statusMessage is not null)
        {
            PairingStatusText = statusMessage;
        }
        CancelPairingCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _volumeDebounceTimer?.Dispose();
        _volumeDebounceTimer = null;
        _brightnessDebounceTimer?.Dispose();
        _brightnessDebounceTimer = null;
        _phoneControlsHighlightCts?.Cancel();
        _phoneControlsHighlightCts?.Dispose();
        _phoneControlsHighlightCts = null;

        _controller.DevicesChanged -= OnDevicesChanged;
        _controller.PairingApprovalRequested -= OnPairingApprovalRequested;
        _controller.PairingStateChanged -= OnPairingStateChanged;
        _controller.PongReceived -= OnPongReceived;
        _controller.DeviceTelemetryChanged -= OnDeviceTelemetryChanged;
        _controller.DeviceControlsChanged -= OnDeviceControlsChanged;
        _controller.FindPhoneStateChanged -= OnFindPhoneStateChanged;
    }
}