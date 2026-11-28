using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Nexus.Core.Protocol;
using Nexus.Desktop.Services;
using Nexus.Host.Pairing;
using Nexus.Runtime;

namespace Nexus.Desktop.ViewModels;

public enum NavSection
{
    Overview,
    Devices,
    FileTransfer,
    Clipboard,
    Notifications,
    Settings
}

public sealed record DeviceViewItem(
    string DeviceId,
    string DeviceName,
    string DeviceKind,
    string ConnectionStatus, // "Authenticated (Online)", "Trusted (Offline)", "Revoked"
    bool IsAuthenticatedOnline,
    bool IsRevoked,
    string LastSeenDisplay);

public sealed class MainViewModel : BaseViewModel, IAsyncDisposable
{
    public const int MaxDiagnosticLogs = 250;
    public const int MaxChatMessages = 200;

    private readonly INexusHostController _controller;
    private readonly IUiDispatcher _dispatcher;
    private readonly Func<string, bool> _confirmRevoke;
    private readonly Func<string, BitmapImage?> _qrRenderer;
    private readonly Timer _countdownTimer;

    private NavSection _selectedSection = NavSection.Overview;
    private HostLifecycleState _lifecycleState = HostLifecycleState.Stopped;
    private bool _isTransitioning;
    private string _hostDeviceId = string.Empty;
    private string _hostName = Environment.MachineName;
    private string _tlsFingerprint = string.Empty;
    private string _dataDir = string.Empty;
    private int _port = 5443;
    private string _portInput = "5443";
    private string _boundEndpointsText = "(Stopped)";
    private string _discoveryStatusText = "Inactive";
    private string _securityStatusText = "Inactive (Host Stopped)";
    private string? _lastError;
    private int _trustedCount;
    private int _authenticatedCount;

    private DeviceViewItem? _selectedDevice;
    private string _outgoingChatText = string.Empty;
    private string _lastSendStatus = string.Empty;
    private string _lastPingStatus = "No ping sent yet";

    private bool _isPairingVisible;
    private BitmapImage? _pairingQrImage;
    private string _activePairingId = string.Empty;
    private DateTimeOffset? _pairingExpiresAtUtc;
    private string _pairingCountdownText = string.Empty;
    private string _pairingStatusText = string.Empty;
    private PendingApprovalRequest? _pendingApproval;
    private bool _disposed;

    public MainViewModel(
        INexusHostController controller,
        IUiDispatcher dispatcher,
        Func<string, bool>? confirmRevoke = null,
        Func<string, BitmapImage?>? qrRenderer = null)
    {
        _controller = controller;
        _dispatcher = dispatcher;
        _confirmRevoke = confirmRevoke ?? (_ => true);
        _qrRenderer = qrRenderer ?? (json => QrBitmapRenderer.RenderInMemory(json));

        StartHostCommand = new AsyncRelayCommand(StartHostAsync, () => !_isTransitioning && _lifecycleState is HostLifecycleState.Stopped or HostLifecycleState.BindFailed);
        StopHostCommand = new AsyncRelayCommand(StopHostAsync, () => !_isTransitioning && _lifecycleState is not HostLifecycleState.Stopped);
        StartPairingCommand = new RelayCommand(StartPairing, () => _lifecycleState == HostLifecycleState.Running);
        CancelPairingCommand = new RelayCommand(CancelPairing, () => _isPairingVisible);
        ApprovePairingCommand = new RelayCommand(ApprovePendingPairing, () => _pendingApproval is not null);
        RejectPairingCommand = new RelayCommand(RejectPendingPairing, () => _pendingApproval is not null);
        RevokeDeviceCommand = new RelayCommand<DeviceViewItem>(RevokeDevice, d => d is not null && !d.IsRevoked);
        SendChatCommand = new RelayCommand(SendChatMessage, () => _selectedDevice is { IsAuthenticatedOnline: true } && !string.IsNullOrWhiteSpace(_outgoingChatText));
        SendPingCommand = new RelayCommand(SendPing, () => _selectedDevice is { IsAuthenticatedOnline: true });

        _controller.StatusChanged += OnStatusChanged;
        _controller.DevicesChanged += OnDevicesChanged;
        _controller.PairingApprovalRequested += OnPairingApprovalRequested;
        _controller.PairingStateChanged += OnPairingStateChanged;
        _controller.ChatMessageReceived += OnChatMessageReceived;
        _controller.PongReceived += OnPongReceived;
        _controller.LogEmitted += OnLogEmitted;

        _countdownTimer = new Timer(_ => UpdateCountdownTick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        ApplyStatus(_controller.CurrentStatus);
        RefreshDevices();
    }

    public ObservableCollection<DeviceViewItem> Devices { get; } = [];
    public ObservableCollection<string> DiagnosticLogs { get; } = [];
    public ObservableCollection<string> ChatMessages { get; } = [];

    public AsyncRelayCommand StartHostCommand { get; }
    public AsyncRelayCommand StopHostCommand { get; }
    public RelayCommand StartPairingCommand { get; }
    public RelayCommand CancelPairingCommand { get; }
    public RelayCommand ApprovePairingCommand { get; }
    public RelayCommand RejectPairingCommand { get; }
    public RelayCommand<DeviceViewItem> RevokeDeviceCommand { get; }
    public RelayCommand SendChatCommand { get; }
    public RelayCommand SendPingCommand { get; }

    public NavSection SelectedSection
    {
        get => _selectedSection;
        set
        {
            if (SetProperty(ref _selectedSection, value))
            {
                OnPropertyChanged(nameof(IsOverviewSelected));
                OnPropertyChanged(nameof(IsDevicesSelected));
                OnPropertyChanged(nameof(IsFileTransferSelected));
                OnPropertyChanged(nameof(IsClipboardSelected));
                OnPropertyChanged(nameof(IsNotificationsSelected));
                OnPropertyChanged(nameof(IsSettingsSelected));
            }
        }
    }

    public bool IsOverviewSelected { get => _selectedSection == NavSection.Overview; set { if (value) SelectedSection = NavSection.Overview; } }
    public bool IsDevicesSelected { get => _selectedSection == NavSection.Devices; set { if (value) SelectedSection = NavSection.Devices; } }
    public bool IsFileTransferSelected { get => _selectedSection == NavSection.FileTransfer; set { if (value) SelectedSection = NavSection.FileTransfer; } }
    public bool IsClipboardSelected { get => _selectedSection == NavSection.Clipboard; set { if (value) SelectedSection = NavSection.Clipboard; } }
    public bool IsNotificationsSelected { get => _selectedSection == NavSection.Notifications; set { if (value) SelectedSection = NavSection.Notifications; } }
    public bool IsSettingsSelected { get => _selectedSection == NavSection.Settings; set { if (value) SelectedSection = NavSection.Settings; } }

    public HostLifecycleState LifecycleState { get => _lifecycleState; private set => SetProperty(ref _lifecycleState, value); }
    public string HostStatusDisplay => _lifecycleState switch
    {
        HostLifecycleState.Stopped => "Stopped",
        HostLifecycleState.Starting => "Starting...",
        HostLifecycleState.Running => "Running (LAN Active)",
        HostLifecycleState.PausedNoLan => "Paused — Waiting for LAN",
        HostLifecycleState.BindFailed => "Bind / Startup Failed",
        _ => _lifecycleState.ToString()
    };

    public bool CanEditSettings => _lifecycleState == HostLifecycleState.Stopped && !_isTransitioning;
    public string HostDeviceId { get => _hostDeviceId; private set => SetProperty(ref _hostDeviceId, value); }
    public string HostName { get => _hostName; private set => SetProperty(ref _hostName, value); }
    public string TlsFingerprint { get => _tlsFingerprint; private set => SetProperty(ref _tlsFingerprint, value); }
    public string DataDir { get => _dataDir; private set => SetProperty(ref _dataDir, value); }
    public string PortInput { get => _portInput; set => SetProperty(ref _portInput, value); }
    public string BoundEndpointsText { get => _boundEndpointsText; private set => SetProperty(ref _boundEndpointsText, value); }
    public string DiscoveryStatusText { get => _discoveryStatusText; private set => SetProperty(ref _discoveryStatusText, value); }
    public string SecurityStatusText { get => _securityStatusText; private set => SetProperty(ref _securityStatusText, value); }
    public string? LastError { get => _lastError; private set => SetProperty(ref _lastError, value); }
    public int TrustedCount { get => _trustedCount; private set => SetProperty(ref _trustedCount, value); }
    public int AuthenticatedCount { get => _authenticatedCount; private set => SetProperty(ref _authenticatedCount, value); }

    public DeviceViewItem? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (SetProperty(ref _selectedDevice, value))
            {
                RevokeDeviceCommand.RaiseCanExecuteChanged();
                SendChatCommand.RaiseCanExecuteChanged();
                SendPingCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string OutgoingChatText
    {
        get => _outgoingChatText;
        set
        {
            if (SetProperty(ref _outgoingChatText, value))
            {
                SendChatCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string LastSendStatus { get => _lastSendStatus; private set => SetProperty(ref _lastSendStatus, value); }
    public string LastPingStatus { get => _lastPingStatus; private set => SetProperty(ref _lastPingStatus, value); }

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

    public async Task StartHostAsync()
    {
        if (!int.TryParse(_portInput, out var parsedPort) || parsedPort is < 1 or > 65535)
        {
            LastError = "Port must be between 1 and 65535.";
            return;
        }

        _port = parsedPort;
        _isTransitioning = true;
        LastError = null;
        RaiseCommandStates();
        try
        {
            await _controller.StartAsync(_port);
        }
        finally
        {
            _isTransitioning = false;
            RaiseCommandStates();
        }
    }

    public async Task StopHostAsync()
    {
        _isTransitioning = true;
        RaiseCommandStates();
        try
        {
            ClearPairingUi();
            await _controller.StopAsync();
        }
        finally
        {
            _isTransitioning = false;
            RaiseCommandStates();
        }
    }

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
    }

    private void RejectPendingPairing()
    {
        var req = _pendingApproval;
        if (req is null) return;
        _controller.RejectPairing(req.PairingId);
        PendingApproval = null;
        ClearPairingUi($"Rejected pairing for {req.DeviceName}.");
    }

    private void RevokeDevice(DeviceViewItem? item)
    {
        if (item is null || item.IsRevoked) return;
        if (!_confirmRevoke(item.DeviceName)) return;
        _controller.RevokeDevice(item.DeviceId);
        RefreshDevices();
    }

    private void SendChatMessage()
    {
        var dev = _selectedDevice;
        var text = _outgoingChatText.Trim();
        if (dev is null || string.IsNullOrEmpty(text)) return;

        var outcome = _controller.SendChatMessage(dev.DeviceId, text);
        if (outcome.Queued)
        {
            AddBounded(ChatMessages, $"Me -> {dev.DeviceName} [Queued]: {text}", MaxChatMessages);
            LastSendStatus = "Message queued for encrypted transmission.";
            OutgoingChatText = string.Empty;
        }
        else
        {
            LastSendStatus = $"Send rejected [{outcome.ErrorCode}]: {outcome.ErrorMessage}";
        }
    }

    private void SendPing()
    {
        var dev = _selectedDevice;
        if (dev is null) return;
        var ok = _controller.SendPing(dev.DeviceId);
        LastPingStatus = ok ? $"Ping queued to {dev.DeviceName}..." : $"Ping failed: {dev.DeviceName} is offline.";
    }

    private void OnStatusChanged(HostStatusSnapshot snapshot) =>
        _dispatcher.Invoke(() => ApplyStatus(snapshot));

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

    private void OnChatMessageReceived(string deviceId, string senderName, string text) =>
        _dispatcher.Invoke(() =>
        {
            var safeSender = ProtocolValidator.SanitizeForLog(senderName, 64);
            var safeText = ProtocolValidator.SanitizeForLog(text, 512);
            AddBounded(ChatMessages, $"{safeSender}: {safeText}", MaxChatMessages);
        });

    private void OnPongReceived(string deviceId, long rttMs) =>
        _dispatcher.Invoke(() =>
        {
            LastPingStatus = $"Pong from {deviceId[..Math.Min(14, deviceId.Length)]}... — RTT: {rttMs} ms";
        });

    private void OnLogEmitted(string message) =>
        _dispatcher.Invoke(() =>
        {
            var clean = ProtocolValidator.SanitizeForLog(message, 256);
            AddBounded(DiagnosticLogs, $"[{DateTime.Now:HH:mm:ss}] {clean}", MaxDiagnosticLogs);
        });

    private void ApplyStatus(HostStatusSnapshot s)
    {
        LifecycleState = s.LifecycleState;
        OnPropertyChanged(nameof(HostStatusDisplay));
        OnPropertyChanged(nameof(CanEditSettings));

        HostDeviceId = string.IsNullOrEmpty(s.HostDeviceId) ? "(Not loaded — start host)" : s.HostDeviceId;
        HostName = s.HostName;
        TlsFingerprint = string.IsNullOrEmpty(s.TlsCertSha256) ? "(Not loaded — start host)" : s.TlsCertSha256;
        DataDir = s.DataDir;
        LastError = s.LastError;

        BoundEndpointsText = s.BoundEndpoints.Count > 0
            ? string.Join(", ", s.BoundEndpoints.Select(u => $"{u.TrimEnd('/')}/ws"))
            : "(None)";

        DiscoveryStatusText = s.IsMdnsAdvertising && s.AdvertisedEndpoints.Count > 0
            ? $"Advertising _nexus._tcp.local. ({string.Join(", ", s.AdvertisedEndpoints)})"
            : "Inactive";

        SecurityStatusText = s.LifecycleState == HostLifecycleState.Running
            ? "Active — TLS 1.2/1.3 + Exact Leaf Pinning + Session-Bound ECDSA P-256"
            : "Inactive (Host not running)";

        if (s.LifecycleState != HostLifecycleState.Running && _isPairingVisible)
        {
            ClearPairingUi("Pairing cleared because host stopped or rebound.");
        }

        RaiseCommandStates();
    }

    private void RefreshDevices()
    {
        var trusted = _controller.ListTrustedDevices();
        var activeSessions = _controller.GetAuthenticatedSessions();
        var onlineIds = activeSessions.Select(s => s.DeviceId).ToHashSet(StringComparer.Ordinal);

        var selectedId = _selectedDevice?.DeviceId;
        Devices.Clear();

        foreach (var d in trusted)
        {
            var isRevoked = d.RevokedAtUtc is not null;
            var isOnline = !isRevoked && onlineIds.Contains(d.DeviceId);
            var status = isRevoked
                ? "Revoked"
                : (isOnline ? "Authenticated (Online)" : "Trusted (Offline)");

            Devices.Add(new DeviceViewItem(
                d.DeviceId,
                d.DeviceName,
                d.DeviceKind,
                status,
                isOnline,
                isRevoked,
                d.LastSeenAtUtc.ToLocalTime().ToString("g")));
        }

        TrustedCount = trusted.Count(d => d.RevokedAtUtc is null);
        AuthenticatedCount = activeSessions.Select(s => s.DeviceId).Distinct(StringComparer.Ordinal).Count();
        SelectedDevice = selectedId is not null ? Devices.FirstOrDefault(x => x.DeviceId == selectedId) : Devices.FirstOrDefault();
    }

    private void UpdateCountdownTick()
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

    private void ClearPairingUi(string? statusMessage = null)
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

    private void RaiseCommandStates()
    {
        StartHostCommand.RaiseCanExecuteChanged();
        StopHostCommand.RaiseCanExecuteChanged();
        StartPairingCommand.RaiseCanExecuteChanged();
        CancelPairingCommand.RaiseCanExecuteChanged();
        RevokeDeviceCommand.RaiseCanExecuteChanged();
        SendChatCommand.RaiseCanExecuteChanged();
        SendPingCommand.RaiseCanExecuteChanged();
    }

    private static void AddBounded(ObservableCollection<string> target, string item, int max)
    {
        target.Insert(0, item);
        while (target.Count > max)
        {
            target.RemoveAt(target.Count - 1);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _countdownTimer.DisposeAsync();

        _controller.StatusChanged -= OnStatusChanged;
        _controller.DevicesChanged -= OnDevicesChanged;
        _controller.PairingApprovalRequested -= OnPairingApprovalRequested;
        _controller.PairingStateChanged -= OnPairingStateChanged;
        _controller.ChatMessageReceived -= OnChatMessageReceived;
        _controller.PongReceived -= OnPongReceived;
        _controller.LogEmitted -= OnLogEmitted;

        await _controller.DisposeAsync();
    }
}
