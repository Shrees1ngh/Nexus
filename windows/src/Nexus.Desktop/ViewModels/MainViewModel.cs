using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Nexus.Core.Protocol;
using Nexus.Desktop.Services;
using Nexus.Host.Clipboard;
using Nexus.Host.Notifications;
using Nexus.Host.Pairing;
using Nexus.Host.Transfers;
using Nexus.Runtime;

namespace Nexus.Desktop.ViewModels;

public enum NavSection
{
    Overview,
    Devices,
    Notifications,
    FileTransfer,
    Settings
}

public sealed record NotificationItemView(
    string Id,
    string DeviceId,
    string NotificationKey,
    string DeviceName,
    string AppName,
    string TitleDisplay,
    string TextDisplay,
    string? SubTextDisplay,
    string TimestampDisplay,
    bool CanDismiss,
    bool IsDismissPending,
    bool IsDismissFailed,
    string? DismissStateText,
    NotificationDismissState DismissState)
{
    public bool CanClickDismiss => CanDismiss && !IsDismissPending;
    public bool CanClickMarkRead => !IsDismissPending;
}

public sealed record DeviceViewItem(
    string DeviceId,
    string DeviceName,
    string DeviceKind,
    string ConnectionStatus, // "Authenticated (Online)", "Trusted (Offline)", "Revoked"
    bool IsAuthenticatedOnline,
    bool IsRevoked,
    string LastSeenDisplay);

public sealed record SelectedFileItem(
    string FullPath,
    string FileName,
    long SizeBytes,
    string SizeDisplay);

public sealed record TransferHistoryViewItem(
    string TransferId,
    string FileName,
    string SizeDisplay,
    string DirectionLabel,
    string PeerDeviceName,
    string TimestampDisplay,
    string FinalStatusLabel,
    bool CanOpenFile,
    bool CanOpenFolder,
    bool CanRetry,
    string? SavedFilePath,
    string? ErrorMessage);

public sealed record FileTransferViewItem(
    string TransferId,
    string FileName,
    string FileTypeLabel,
    string PeerDeviceName,
    string DirectionLabel,
    double ProgressPercent,
    string ProgressText,
    string SpeedAndEtaText,
    FileTransferState State,
    string StateLabel,
    string QueuePositionLabel,
    bool IsIncomingOffer,
    bool IsQueued,
    bool IsActive,
    bool CanPause,
    bool CanResume,
    bool CanRetry,
    bool IsCompleted,
    string? BatchId,
    string? FinalFilePath,
    string? ErrorMessage)
{
    public bool CanOpenFile => IsCompleted && !string.IsNullOrEmpty(FinalFilePath);
}

public sealed class MainViewModel : BaseViewModel, IAsyncDisposable
{
    public const int MaxDiagnosticLogs = 250;
    public const int MaxChatMessages = 200;

    private readonly INexusHostController _controller;
    private readonly IUiDispatcher _dispatcher;
    private readonly Func<string, bool> _confirmRevoke;
    private readonly Func<string, BitmapImage?> _qrRenderer;
    private readonly DesktopSettingsStore _settingsStore;
    private readonly IStartupRegistrationService? _startupService;
    private readonly Action? _requestExit;
    private readonly System.Threading.Timer _countdownTimer;
    private DesktopSettings _desktopSettings;
    private string? _startupStatusText;
    private string? _settingsNotice;
    private bool _isCloseToTrayPromptVisible;
    private bool _dontShowCloseToTrayPromptAgain;
    private Action? _hideToTrayAction;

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
        Func<string, BitmapImage?>? qrRenderer = null,
        DesktopSettingsStore? settingsStore = null,
        IStartupRegistrationService? startupService = null,
        Action? requestExit = null)
    {
        _controller = controller;
        _dispatcher = dispatcher;
        _confirmRevoke = confirmRevoke ?? (_ => true);
        _qrRenderer = qrRenderer ?? (json => QrBitmapRenderer.RenderInMemory(json));
        _settingsStore = settingsStore ?? new DesktopSettingsStore(controller.CurrentStatus.DataDir);
        _startupService = startupService;
        _requestExit = requestExit;

        var (loadedSettings, settingsWarning) = _settingsStore.Load();
        _desktopSettings = loadedSettings;
        _settingsNotice = settingsWarning;

        StartHostCommand = new AsyncRelayCommand(StartHostAsync, () => !_isTransitioning && _lifecycleState is HostLifecycleState.Stopped or HostLifecycleState.BindFailed);
        StopHostCommand = new AsyncRelayCommand(StopHostAsync, () => !_isTransitioning && _lifecycleState is not HostLifecycleState.Stopped);
        StartPairingCommand = new RelayCommand(StartPairing, () => _lifecycleState == HostLifecycleState.Running);
        CancelPairingCommand = new RelayCommand(CancelPairing, () => _isPairingVisible);
        ApprovePairingCommand = new RelayCommand(ApprovePendingPairing, () => _pendingApproval is not null);
        RejectPairingCommand = new RelayCommand(RejectPendingPairing, () => _pendingApproval is not null);
        DisconnectDeviceCommand = new AsyncRelayCommand(DisconnectSelectedDeviceAsync, () => !_isTransitioning && _selectedDevice is { IsAuthenticatedOnline: true });
        RevokeDeviceCommand = new RelayCommand<DeviceViewItem>(RevokeDevice, d => d is not null && !d.IsRevoked);
        SendChatCommand = new RelayCommand(SendChatMessage, () => _selectedDevice is { IsAuthenticatedOnline: true } && !string.IsNullOrWhiteSpace(_outgoingChatText));
        SendPingCommand = new RelayCommand(SendPing, () => _selectedDevice is { IsAuthenticatedOnline: true });
        SendClipboardCommand = new RelayCommand(SendCurrentClipboard, () => _selectedDevice is { IsAuthenticatedOnline: true });
        CopyReceivedClipboardCommand = new RelayCommand(CopyReceivedClipboard, () => HasPendingReceivedClipboard);
        ToggleClipboardPauseCommand = new RelayCommand(() => IsClipboardSyncPaused = !IsClipboardSyncPaused);
        ToggleNotificationsPauseCommand = new RelayCommand(() => IsNotificationsPaused = !IsNotificationsPaused);
        MarkNotificationReadCommand = new RelayCommand<string>(MarkNotificationRead);
        DismissNotificationCommand = new RelayCommand<string>(DismissNotification);
        DismissAllNotificationsCommand = new RelayCommand(DismissAllNotifications, () => _selectedDevice is not null && Notifications.Any(n => n.DeviceId == _selectedDevice.DeviceId && n.CanDismiss && !n.IsDismissPending));
        ClearNotificationFeedCommand = new RelayCommand(ClearNotificationFeed, () => Notifications.Count > 0);
        RefreshNotificationsSnapshotCommand = new RelayCommand(RefreshNotificationsSnapshot, () => _selectedDevice is { IsAuthenticatedOnline: true } && NotificationMirrorForSelectedDevice);
        CopyHistoryEntryCommand = new RelayCommand<ClipboardHistoryEntry>(CopyHistoryEntry);
        DeleteHistoryEntryCommand = new RelayCommand<ClipboardHistoryEntry>(DeleteHistoryEntry);
        ClearClipboardHistoryCommand = new RelayCommand(ClearClipboardHistory);
        RunHistoryContextActionCommand = new RelayCommand<ClipboardHistoryEntry>(RunHistoryContextAction);
        PickFileToSendCommand = new RelayCommand(PickFileToSend);
        PickFolderToSendCommand = new RelayCommand(PickFolderToSend);
        SendSelectedFileCommand = new RelayCommand(SendSelectedFile, () => _selectedDevice is { IsAuthenticatedOnline: true } && (SelectedFilesToSend.Count > 0 || !string.IsNullOrWhiteSpace(_selectedFileToSendPath)));
        ClearSelectedFilesCommand = new RelayCommand(ClearSelectedFiles, () => SelectedFilesToSend.Count > 0);
        RemoveSelectedFileCommand = new RelayCommand<string>(RemoveSelectedFile);
        PickReceiveFolderCommand = new RelayCommand(PickReceiveFolder);
        AcceptFileTransferCommand = new RelayCommand<string>(AcceptFileTransfer);
        RejectFileTransferCommand = new RelayCommand<string>(RejectFileTransfer);
        AcceptIncomingBatchCommand = new RelayCommand<string>(AcceptIncomingBatch);
        RejectIncomingBatchCommand = new RelayCommand<string>(RejectIncomingBatch);
        CancelFileTransferCommand = new RelayCommand<string>(CancelFileTransfer);
        CancelAllTransfersCommand = new RelayCommand(CancelAllTransfers, () => FileTransfers.Any(t => t.IsActive || t.IsQueued));
        RemoveQueuedTransferCommand = new RelayCommand<string>(RemoveQueuedTransfer);
        RetryTransferCommand = new RelayCommand<string>(RetryTransfer);
        PauseTransferCommand = new RelayCommand<string>(PauseTransfer);
        ResumeTransferCommand = new RelayCommand<string>(ResumeTransfer);
        OpenReceivedFileCommand = new RelayCommand<string>(OpenReceivedFile);
        OpenReceivedLocationCommand = new RelayCommand<string>(OpenReceivedLocation);
        ClearTransferHistoryCommand = new RelayCommand(ClearTransferHistory);
        ExitNexusCommand = new RelayCommand(() => _requestExit?.Invoke());
        ConfirmCloseToTrayPromptCommand = new RelayCommand(ConfirmCloseToTrayPrompt);
        DismissCloseToTrayPromptCommand = new RelayCommand(() => IsCloseToTrayPromptVisible = false);

        ReconcileStartupStatus();

        _controller.StatusChanged += OnStatusChanged;
        _controller.DevicesChanged += OnDevicesChanged;
        _controller.PairingApprovalRequested += OnPairingApprovalRequested;
        _controller.PairingStateChanged += OnPairingStateChanged;
        _controller.ChatMessageReceived += OnChatMessageReceived;
        _controller.PongReceived += OnPongReceived;
        _controller.LogEmitted += OnLogEmitted;
        _controller.FileTransferUpdated += OnFileTransferUpdated;
        _controller.TransferQueueChanged += OnTransferQueueChanged;
        _controller.ClipboardUpdated += OnClipboardUpdated;
        _controller.ApplyLocalClipboardRequested += OnApplyLocalClipboardRequested;
        _controller.NotificationsUpdated += OnNotificationsUpdated;
        _controller.NotificationAlertRequested += OnNotificationAlertRequested;

        _countdownTimer = new System.Threading.Timer(_ => UpdateCountdownTick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        ApplyStatus(_controller.CurrentStatus);
        RefreshDevices();
        ApplyNotificationFeedSnapshot(_controller.GetNotificationFeed());
        RefreshTransferQueueAndHistory();
    }

    public ObservableCollection<DeviceViewItem> Devices { get; } = [];
    public ObservableCollection<string> DiagnosticLogs { get; } = [];
    public ObservableCollection<string> ChatMessages { get; } = [];
    public ObservableCollection<SelectedFileItem> SelectedFilesToSend { get; } = [];
    public ObservableCollection<FileTransferViewItem> FileTransfers { get; } = [];
    public ObservableCollection<TransferHistoryViewItem> TransferHistory { get; } = [];
    public ObservableCollection<NotificationItemView> Notifications { get; } = [];

    public AsyncRelayCommand StartHostCommand { get; }
    public AsyncRelayCommand StopHostCommand { get; }
    public RelayCommand StartPairingCommand { get; }
    public RelayCommand CancelPairingCommand { get; }
    public RelayCommand ApprovePairingCommand { get; }
    public RelayCommand RejectPairingCommand { get; }
    public AsyncRelayCommand DisconnectDeviceCommand { get; }
    public RelayCommand<DeviceViewItem> RevokeDeviceCommand { get; }
    public RelayCommand SendChatCommand { get; }
    public RelayCommand SendPingCommand { get; }
    public RelayCommand SendClipboardCommand { get; }
    public RelayCommand CopyReceivedClipboardCommand { get; }
    public RelayCommand ToggleClipboardPauseCommand { get; }
    public RelayCommand ToggleNotificationsPauseCommand { get; }
    public RelayCommand<string> MarkNotificationReadCommand { get; }
    public RelayCommand<string> DismissNotificationCommand { get; }
    public RelayCommand DismissAllNotificationsCommand { get; }
    public RelayCommand ClearNotificationFeedCommand { get; }
    public RelayCommand RefreshNotificationsSnapshotCommand { get; }
    public RelayCommand<ClipboardHistoryEntry> CopyHistoryEntryCommand { get; }
    public RelayCommand<ClipboardHistoryEntry> DeleteHistoryEntryCommand { get; }
    public RelayCommand ClearClipboardHistoryCommand { get; }
    public RelayCommand<ClipboardHistoryEntry> RunHistoryContextActionCommand { get; }
    public ObservableCollection<ClipboardHistoryEntry> ClipboardHistoryEntries { get; } = [];
    public RelayCommand PickFileToSendCommand { get; }
    public RelayCommand PickFolderToSendCommand { get; }
    public RelayCommand SendSelectedFileCommand { get; }
    public RelayCommand ClearSelectedFilesCommand { get; }
    public RelayCommand<string> RemoveSelectedFileCommand { get; }
    public RelayCommand PickReceiveFolderCommand { get; }
    public RelayCommand<string> AcceptFileTransferCommand { get; }
    public RelayCommand<string> RejectFileTransferCommand { get; }
    public RelayCommand<string> AcceptIncomingBatchCommand { get; }
    public RelayCommand<string> RejectIncomingBatchCommand { get; }
    public RelayCommand<string> CancelFileTransferCommand { get; }
    public RelayCommand CancelAllTransfersCommand { get; }
    public RelayCommand<string> RemoveQueuedTransferCommand { get; }
    public RelayCommand<string> RetryTransferCommand { get; }
    public RelayCommand<string> PauseTransferCommand { get; }
    public RelayCommand<string> ResumeTransferCommand { get; }
    public RelayCommand<string> OpenReceivedFileCommand { get; }
    public RelayCommand<string> OpenReceivedLocationCommand { get; }
    public RelayCommand ClearTransferHistoryCommand { get; }
    public RelayCommand ExitNexusCommand { get; }
    public RelayCommand ConfirmCloseToTrayPromptCommand { get; }
    public RelayCommand DismissCloseToTrayPromptCommand { get; }

    public event Action<HostLifecycleState, bool>? TrayStateUpdated;

    public bool IsTransitioning => _isTransitioning;

    public bool StartWithWindows
    {
        get => _desktopSettings.StartWithWindows;
        set
        {
            if (_desktopSettings.StartWithWindows == value) return;
            if (_startupService is not null)
            {
                var (ok, err) = _startupService.SetEnabled(value, _desktopSettings.StartMinimized);
                if (!ok)
                {
                    StartupStatusText = err;
                    OnPropertyChanged(nameof(StartWithWindows));
                    return;
                }
            }
            _desktopSettings = _desktopSettings with { StartWithWindows = value };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged();
            ReconcileStartupStatus();
        }
    }

    public bool StartMinimized
    {
        get => _desktopSettings.StartMinimized;
        set
        {
            if (_desktopSettings.StartMinimized == value) return;
            _desktopSettings = _desktopSettings with { StartMinimized = value };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged();
            if (_desktopSettings.StartWithWindows && _startupService is not null)
            {
                var (ok, err) = _startupService.SetEnabled(true, value);
                if (!ok) StartupStatusText = err;
                else ReconcileStartupStatus();
            }
        }
    }

    public bool AutoStartHostOnLaunch
    {
        get => _desktopSettings.AutoStartHostOnLaunch;
        set
        {
            if (_desktopSettings.AutoStartHostOnLaunch == value) return;
            _desktopSettings = _desktopSettings with { AutoStartHostOnLaunch = value };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged();
        }
    }

    public bool MinimizeToTray
    {
        get => _desktopSettings.MinimizeToTray;
        set
        {
            if (_desktopSettings.MinimizeToTray == value) return;
            _desktopSettings = _desktopSettings with { MinimizeToTray = value };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged();
        }
    }

    public bool CloseToTray
    {
        get => _desktopSettings.CloseToTray;
        set
        {
            if (_desktopSettings.CloseToTray == value) return;
            _desktopSettings = _desktopSettings with { CloseToTray = value };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged();
        }
    }

    public string? StartupStatusText { get => _startupStatusText; private set => SetProperty(ref _startupStatusText, value); }
    public string? SettingsNotice { get => _settingsNotice; private set => SetProperty(ref _settingsNotice, value); }
    public bool HasSeenTrayNotice => _desktopSettings.HasSeenTrayNotice;
    public bool IsCloseToTrayPromptVisible { get => _isCloseToTrayPromptVisible; private set => SetProperty(ref _isCloseToTrayPromptVisible, value); }
    public bool DontShowCloseToTrayPromptAgain { get => _dontShowCloseToTrayPromptAgain; set => SetProperty(ref _dontShowCloseToTrayPromptAgain, value); }

    public void SetHideToTrayAction(Action hideToTrayAction) => _hideToTrayAction = hideToTrayAction;

    public void ShowCloseToTrayPrompt()
    {
        DontShowCloseToTrayPromptAgain = false;
        IsCloseToTrayPromptVisible = true;
    }

    private void ConfirmCloseToTrayPrompt()
    {
        if (DontShowCloseToTrayPromptAgain && !_desktopSettings.HasSeenTrayNotice)
        {
            _desktopSettings = _desktopSettings with { HasSeenTrayNotice = true };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged(nameof(HasSeenTrayNotice));
        }
        IsCloseToTrayPromptVisible = false;
        _hideToTrayAction?.Invoke();
    }

    public bool TryMarkFirstTrayNotice()
    {
        if (_desktopSettings.HasSeenTrayNotice) return false;
        _desktopSettings = _desktopSettings with { HasSeenTrayNotice = true };
        _settingsStore.Save(_desktopSettings);
        SettingsNotice = "Nexus has been minimized to the system tray and is still active in the background. Use 'Exit Nexus' from the tray menu or sidebar to stop the host completely.";
        return true;
    }

    private void ReconcileStartupStatus()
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
        if (_desktopSettings.StartWithWindows && !state.IsRegistered && !state.IsExternallyDisabled)
        {
            _desktopSettings = _desktopSettings with { StartWithWindows = false };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged(nameof(StartWithWindows));
        }
    }

    public NavSection SelectedSection
    {
        get => _selectedSection;
        set
        {
            if (SetProperty(ref _selectedSection, value))
            {
                OnPropertyChanged(nameof(IsOverviewSelected));
                OnPropertyChanged(nameof(IsDevicesSelected));
                OnPropertyChanged(nameof(IsNotificationsSelected));
                OnPropertyChanged(nameof(IsFileTransferSelected));
                OnPropertyChanged(nameof(IsSettingsSelected));
            }
        }
    }

    public bool IsOverviewSelected { get => _selectedSection == NavSection.Overview; set { if (value) SelectedSection = NavSection.Overview; } }
    public bool IsDevicesSelected { get => _selectedSection == NavSection.Devices; set { if (value) SelectedSection = NavSection.Devices; } }
    public bool IsNotificationsSelected { get => _selectedSection == NavSection.Notifications; set { if (value) SelectedSection = NavSection.Notifications; } }
    public bool IsFileTransferSelected { get => _selectedSection == NavSection.FileTransfer; set { if (value) SelectedSection = NavSection.FileTransfer; } }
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
    public string AppVersionDisplay { get; } = ResolveAppVersionDisplay();

    private static string ResolveAppVersionDisplay()
    {
        var attr = typeof(MainViewModel).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        return string.IsNullOrWhiteSpace(attr) ? "Nexus Desktop" : $"v{attr.Split('+')[0]}";
    }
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
                DisconnectDeviceCommand.RaiseCanExecuteChanged();
                RevokeDeviceCommand.RaiseCanExecuteChanged();
                SendChatCommand.RaiseCanExecuteChanged();
                SendPingCommand.RaiseCanExecuteChanged();
                SendClipboardCommand.RaiseCanExecuteChanged();
                SendSelectedFileCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(AutoAcceptForSelectedDevice));
                OnPropertyChanged(nameof(ClipboardSyncForSelectedDevice));
                OnPropertyChanged(nameof(ClipboardAutoSendForSelectedDevice));
                OnPropertyChanged(nameof(ClipboardAutoReceiveForSelectedDevice));
                OnPropertyChanged(nameof(ClipboardAvailabilityText));
                OnPropertyChanged(nameof(NotificationMirrorForSelectedDevice));
                RefreshNotificationStatusPresentation();
                DismissAllNotificationsCommand.RaiseCanExecuteChanged();
                RefreshNotificationsSnapshotCommand.RaiseCanExecuteChanged();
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

    private async Task DisconnectSelectedDeviceAsync()
    {
        var item = _selectedDevice;
        if (item is null || !item.IsAuthenticatedOnline) return;
        _isTransitioning = true;
        DisconnectDeviceCommand.RaiseCanExecuteChanged();
        try
        {
            var outcome = await _controller.DisconnectDeviceAsync(item.DeviceId);
            LastPingStatus = outcome.Message;
            RefreshDevices();
        }
        finally
        {
            _isTransitioning = false;
            DisconnectDeviceCommand.RaiseCanExecuteChanged();
        }
    }

    private void RevokeDevice(DeviceViewItem? item)
    {
        if (item is null || item.IsRevoked) return;
        if (!_confirmRevoke(item.DeviceName)) return;
        var notifList = _desktopSettings.NotificationMirrorDeviceIds?.ToList();
        if (notifList is not null && notifList.RemoveAll(id => string.Equals(id, item.DeviceId, StringComparison.Ordinal)) > 0)
        {
            _desktopSettings = _desktopSettings with { NotificationMirrorDeviceIds = notifList };
            _settingsStore.Save(_desktopSettings);
        }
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

        if (s.LifecycleState == HostLifecycleState.Running)
        {
            SyncAutoAcceptToController();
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
        SyncAutoAcceptToController();
        RefreshClipboardMonitoring();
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
        TrayStateUpdated?.Invoke(_lifecycleState, _isTransitioning);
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
        _controller.FileTransferUpdated -= OnFileTransferUpdated;
        _controller.TransferQueueChanged -= OnTransferQueueChanged;
        _controller.ClipboardUpdated -= OnClipboardUpdated;
        _controller.ApplyLocalClipboardRequested -= OnApplyLocalClipboardRequested;
        _controller.NotificationsUpdated -= OnNotificationsUpdated;
        _controller.NotificationAlertRequested -= OnNotificationAlertRequested;

        await _controller.DisposeAsync();
    }

    private string? _selectedFileToSendPath;
    private string _receiveDestinationDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Downloads",
        "Nexus");
    private string? _fileTransferStatusText;
    private FileTransferViewItem? _pendingIncomingOffer;
    private double _batchProgressPercent;
    private string _batchProgressText = string.Empty;
    private bool _hasBatchProgress;
    private string? _pendingIncomingBatchId;
    private Func<IReadOnlyList<string>>? _pickFilesAction;
    private Func<string?>? _pickFolderAction;
    private Action<string, string>? _showTransferNoticeAction;

    public bool AutoAcceptTrustedFiles
    {
        get => _desktopSettings.AutoAcceptTrustedFiles;
        set
        {
            if (_desktopSettings.AutoAcceptTrustedFiles == value) return;
            _desktopSettings = _desktopSettings with { AutoAcceptTrustedFiles = value };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged();
            SyncAutoAcceptToController();
        }
    }

    public bool AutoAcceptForSelectedDevice
    {
        get
        {
            var dev = _selectedDevice;
            if (dev is null) return false;
            return _desktopSettings.AutoAcceptDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
        }
        set
        {
            var dev = _selectedDevice;
            if (dev is null) return;
            var list = (_desktopSettings.AutoAcceptDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            _desktopSettings = _desktopSettings with { AutoAcceptDeviceIds = list };
            _settingsStore.Save(_desktopSettings);
            _controller.SetAutoAcceptForDevice(dev.DeviceId, value);
            OnPropertyChanged();
        }
    }

    private void SyncAutoAcceptToController()
    {
        foreach (var dev in Devices)
        {
            var enabled = AutoAcceptTrustedFiles ||
                _desktopSettings.AutoAcceptDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
            _controller.SetAutoAcceptForDevice(dev.DeviceId, enabled);

            var clipEnabled = _desktopSettings.ClipboardSyncDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
            var autoSendEnabled = _desktopSettings.ClipboardAutoSendDeviceIds is null
                ? clipEnabled
                : _desktopSettings.ClipboardAutoSendDeviceIds.Contains(dev.DeviceId, StringComparer.Ordinal);
            var autoReceiveEnabled = _desktopSettings.ClipboardAutoReceiveDeviceIds is null
                ? clipEnabled
                : _desktopSettings.ClipboardAutoReceiveDeviceIds.Contains(dev.DeviceId, StringComparer.Ordinal);
            _controller.SetClipboardSyncForDevice(dev.DeviceId, clipEnabled);
            _controller.SetClipboardAutoSendForDevice(dev.DeviceId, autoSendEnabled);
            _controller.SetClipboardAutoReceiveForDevice(dev.DeviceId, autoReceiveEnabled);

            var notifEnabled = _desktopSettings.NotificationMirrorDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
            _controller.SetNotificationMirrorForDevice(dev.DeviceId, notifEnabled);
        }
        RefreshNotificationStatusPresentation();
    }

    private string _clipboardStatusText = "Clipboard sync is off for this device.";
    private bool _hasPendingReceivedClipboard;
    private Func<WindowsClipboardContent>? _readRichClipboardAction;
    private Func<string, uint?, string?, bool>? _writeLocalClipboardAction;
    private Func<IReadOnlyList<string>, bool>? _writeLocalClipboardFilesAction;
    private Action<bool>? _setClipboardMonitoring;
    private Action<bool>? _setIncludeClipboardHistory;

    public string ClipboardStatusText
    {
        get => _clipboardStatusText;
        private set => SetProperty(ref _clipboardStatusText, value);
    }

    public bool HasPendingReceivedClipboard
    {
        get => _hasPendingReceivedClipboard;
        private set
        {
            if (SetProperty(ref _hasPendingReceivedClipboard, value))
            {
                CopyReceivedClipboardCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ClipboardAvailabilityText
    {
        get
        {
            var dev = _selectedDevice;
            if (dev is null) return "Availability: Select a paired device.";
            if (!dev.IsAuthenticatedOnline) return "Availability: Device offline (sync paused).";
            if (!SupportsClipboard(dev.DeviceId)) return "Availability: Peer does not support clipboard sync.";
            if (!ClipboardSyncForSelectedDevice) return "Availability: Opt-in disabled.";
            return "Availability: Ready over TLS WebSocket.";
        }
    }

    public bool ClipboardSyncForSelectedDevice
    {
        get
        {
            var dev = _selectedDevice;
            if (dev is null) return false;
            return _desktopSettings.ClipboardSyncDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
        }
        set
        {
            var dev = _selectedDevice;
            if (dev is null) return;
            var list = (_desktopSettings.ClipboardSyncDeviceIds ?? []).ToList();
            var sendList = (_desktopSettings.ClipboardAutoSendDeviceIds ?? _desktopSettings.ClipboardSyncDeviceIds ?? []).ToList();
            var receiveList = (_desktopSettings.ClipboardAutoReceiveDeviceIds ?? _desktopSettings.ClipboardSyncDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
                if (!sendList.Contains(dev.DeviceId, StringComparer.Ordinal)) sendList.Add(dev.DeviceId);
                if (!receiveList.Contains(dev.DeviceId, StringComparer.Ordinal)) receiveList.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
                sendList.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
                receiveList.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            _desktopSettings = _desktopSettings with
            {
                ClipboardSyncDeviceIds = list,
                ClipboardAutoSendDeviceIds = sendList,
                ClipboardAutoReceiveDeviceIds = receiveList
            };
            _settingsStore.Save(_desktopSettings);
            _controller.SetClipboardSyncForDevice(dev.DeviceId, value);
            _controller.SetClipboardAutoSendForDevice(dev.DeviceId, value);
            _controller.SetClipboardAutoReceiveForDevice(dev.DeviceId, value);
            RefreshClipboardMonitoring();
            ClipboardStatusText = value
                ? $"Universal clipboard enabled for {dev.DeviceName}."
                : $"Universal clipboard disabled for {dev.DeviceName}.";
            OnPropertyChanged();
            OnPropertyChanged(nameof(ClipboardAvailabilityText));
            OnPropertyChanged(nameof(ClipboardAutoSendForSelectedDevice));
            OnPropertyChanged(nameof(ClipboardAutoReceiveForSelectedDevice));
        }
    }

    public bool ClipboardAutoSendForSelectedDevice
    {
        get
        {
            var dev = _selectedDevice;
            if (dev is null) return false;
            if (_desktopSettings.ClipboardAutoSendDeviceIds is null) return ClipboardSyncForSelectedDevice;
            return _desktopSettings.ClipboardAutoSendDeviceIds.Contains(dev.DeviceId, StringComparer.Ordinal);
        }
        set
        {
            var dev = _selectedDevice;
            if (dev is null) return;
            var list = (_desktopSettings.ClipboardAutoSendDeviceIds ?? _desktopSettings.ClipboardSyncDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            _desktopSettings = _desktopSettings with { ClipboardAutoSendDeviceIds = list };
            _settingsStore.Save(_desktopSettings);
            _controller.SetClipboardAutoSendForDevice(dev.DeviceId, value);
            RefreshClipboardMonitoring();
            OnPropertyChanged();
        }
    }

    public bool ClipboardAutoReceiveForSelectedDevice
    {
        get
        {
            var dev = _selectedDevice;
            if (dev is null) return false;
            if (_desktopSettings.ClipboardAutoReceiveDeviceIds is null) return ClipboardSyncForSelectedDevice;
            return _desktopSettings.ClipboardAutoReceiveDeviceIds.Contains(dev.DeviceId, StringComparer.Ordinal);
        }
        set
        {
            var dev = _selectedDevice;
            if (dev is null) return;
            var list = (_desktopSettings.ClipboardAutoReceiveDeviceIds ?? _desktopSettings.ClipboardSyncDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            _desktopSettings = _desktopSettings with { ClipboardAutoReceiveDeviceIds = list };
            _settingsStore.Save(_desktopSettings);
            _controller.SetClipboardAutoReceiveForDevice(dev.DeviceId, value);
            RefreshClipboardMonitoring();
            OnPropertyChanged();
        }
    }

    public bool IncludeReceivedClipsInHistory
    {
        get => _desktopSettings.IncludeReceivedClipsInHistory;
        set
        {
            if (_desktopSettings.IncludeReceivedClipsInHistory == value) return;
            _desktopSettings = _desktopSettings with { IncludeReceivedClipsInHistory = value };
            _settingsStore.Save(_desktopSettings);
            _setIncludeClipboardHistory?.Invoke(value);
            OnPropertyChanged();
        }
    }

    public bool IsClipboardSyncPaused
    {
        get => _controller.IsClipboardPaused;
        set
        {
            _controller.SetClipboardPaused(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ClipboardPauseButtonText));
            OnPropertyChanged(nameof(ClipboardAvailabilityText));
        }
    }

    public string ClipboardPauseButtonText => IsClipboardSyncPaused ? "Resume Sync" : "Pause Sync";

    public bool ClipboardHistoryEnabled
    {
        get => _desktopSettings.ClipboardHistoryEnabled;
        set
        {
            if (_desktopSettings.ClipboardHistoryEnabled == value) return;
            _desktopSettings = _desktopSettings with { ClipboardHistoryEnabled = value };
            _settingsStore.Save(_desktopSettings);
            _controller.SetClipboardHistoryEnabled(value);
            RefreshClipboardHistory();
            OnPropertyChanged();
        }
    }

    public bool CopyReceivedFilesToClipboard
    {
        get => _desktopSettings.CopyReceivedFilesToClipboard;
        set
        {
            if (_desktopSettings.CopyReceivedFilesToClipboard == value) return;
            _desktopSettings = _desktopSettings with { CopyReceivedFilesToClipboard = value };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged();
        }
    }

    internal void SetClipboardHandlers(
        Func<WindowsClipboardContent> readClipboard,
        Func<string, uint?, string?, bool> writeClipboard,
        Func<IReadOnlyList<string>, bool> writeClipboardFiles,
        Action<bool> setMonitoring,
        Action<bool>? setIncludeInHistory = null)
    {
        _readRichClipboardAction = readClipboard;
        _writeLocalClipboardAction = writeClipboard;
        _writeLocalClipboardFilesAction = writeClipboardFiles;
        _setClipboardMonitoring = setMonitoring;
        _setIncludeClipboardHistory = setIncludeInHistory;
        _setIncludeClipboardHistory?.Invoke(_desktopSettings.IncludeReceivedClipsInHistory);
        _controller.SetClipboardHistoryEnabled(_desktopSettings.ClipboardHistoryEnabled);
        RefreshClipboardHistory();
    }

    private void RefreshClipboardHistory()
    {
        ClipboardHistoryEntries.Clear();
        if (!ClipboardHistoryEnabled) return;
        foreach (var entry in _controller.GetClipboardHistory())
        {
            ClipboardHistoryEntries.Add(entry);
        }
    }

    private void CopyHistoryEntry(ClipboardHistoryEntry? entry)
    {
        if (entry is null) return;
        if (_writeLocalClipboardAction?.Invoke(entry.Text, null, entry.HtmlText) == true)
        {
            ClipboardStatusText = $"Copied {entry.Text.Length} chars from history.";
        }
    }

    private void DeleteHistoryEntry(ClipboardHistoryEntry? entry)
    {
        if (entry is null) return;
        if (_controller.DeleteClipboardHistoryEntry(entry.Id))
        {
            RefreshClipboardHistory();
        }
    }

    private void ClearClipboardHistory()
    {
        _controller.ClearClipboardHistory();
        RefreshClipboardHistory();
        ClipboardStatusText = "Encrypted clipboard history cleared.";
    }

    private void RunHistoryContextAction(ClipboardHistoryEntry? entry)
    {
        if (entry is null || string.IsNullOrWhiteSpace(entry.DetectedValue)) return;
        try
        {
            var target = entry.DetectedKind switch
            {
                "url" => entry.DetectedValue,
                "email" => $"mailto:{entry.DetectedValue}",
                "phone" => $"tel:{entry.DetectedValue}",
                _ => null
            };
            if (target is not null)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true });
            }
        }
        catch { }
    }

    private bool SupportsClipboard(string id) => _controller.GetAuthenticatedSessions()
        .Where(s => s.DeviceId == id)
        .OrderByDescending(s => s.ConnectedAtUtc).ThenBy(s => s.SessionId, StringComparer.Ordinal)
        .FirstOrDefault()?.Capabilities?.Any(c => c is Capabilities.ClipboardSyncV1 or Capabilities.ClipboardV1) == true;

    private bool SupportsClipboardMedia(string id) => _controller.GetAuthenticatedSessions()
        .Where(s => s.DeviceId == id)
        .OrderByDescending(s => s.ConnectedAtUtc).ThenBy(s => s.SessionId, StringComparer.Ordinal)
        .FirstOrDefault()?.Capabilities?.Contains(Capabilities.ClipboardMediaV1, StringComparer.Ordinal) == true;

    public void RefreshClipboardMonitoring()
    {
        _setClipboardMonitoring?.Invoke(Devices.Any(d => d.IsAuthenticatedOnline &&
            (_controller.IsClipboardAutoSendEnabledForDevice(d.DeviceId) ||
                _controller.IsClipboardAutoReceiveEnabledForDevice(d.DeviceId)) && SupportsClipboard(d.DeviceId)));
    }

    public void NotifyLocalClipboardChanged()
    {
        _controller.RecordLocalClipboardChange();
        var targets = Devices.Where(d => d.IsAuthenticatedOnline &&
            _controller.IsClipboardAutoSendEnabledForDevice(d.DeviceId) && SupportsClipboard(d.DeviceId)).ToList();
        if (targets.Count == 0 || _readRichClipboardAction is null) return;
        var content = _readRichClipboardAction();
        DispatchClipboardContent(targets, content, requireAutoSyncEnabled: true);
    }

    private void SendCurrentClipboard()
    {
        var dev = _selectedDevice;
        if (dev is null || !dev.IsAuthenticatedOnline || _readRichClipboardAction is null) return;
        if (!ClipboardSyncForSelectedDevice || !SupportsClipboard(dev.DeviceId))
        {
            ClipboardStatusText = ClipboardAvailabilityText;
            return;
        }
        var content = _readRichClipboardAction();
        DispatchClipboardContent([dev], content, requireAutoSyncEnabled: false);
    }

    private void DispatchClipboardContent(IReadOnlyList<DeviceViewItem> targets, WindowsClipboardContent content, bool requireAutoSyncEnabled)
    {
        if (content.IsSensitive || !string.IsNullOrEmpty(content.Text))
        {
            foreach (var dev in targets)
            {
                var (sent, msg) = _controller.PublishClipboard(dev.DeviceId, content.Text, content.IsSensitive, requireAutoSyncEnabled, content.HtmlText);
                if (sent && msg is not null) ClipboardStatusText = msg;
                else if (!requireAutoSyncEnabled && msg is not null) ClipboardStatusText = msg;
            }
            return;
        }
        if (!string.IsNullOrEmpty(content.ImagePngPath))
        {
            var anyClaimed = false;
            foreach (var dev in targets)
            {
                if (!SupportsClipboardMedia(dev.DeviceId))
                {
                    if (!requireAutoSyncEnabled) ClipboardStatusText = $"{dev.DeviceName} does not support clipboard images.";
                    continue;
                }
                if (!_controller.TryClaimClipboardImageSend(dev.DeviceId, content.ImageSha256Hex, requireAutoSyncEnabled)) continue;
                if (_controller.EnqueueClipboardImage(dev.DeviceId, content.ImagePngPath))
                {
                    anyClaimed = true;
                    ClipboardStatusText = $"Sending clipboard image to {dev.DeviceName}…";
                }
                else if (!requireAutoSyncEnabled)
                {
                    ClipboardStatusText = "Could not send clipboard image.";
                }
            }
            if (!anyClaimed)
            {
                try { File.Delete(content.ImagePngPath); } catch { }
            }
            return;
        }
        if (content.FilePaths is { Count: > 0 })
        {
            foreach (var dev in targets)
            {
                var (queued, _) = _controller.EnqueueFiles(dev.DeviceId, content.FilePaths);
                if (queued > 0) ClipboardStatusText = $"Queued {queued} clipboard file(s) for {dev.DeviceName}.";
            }
            return;
        }
        if (!requireAutoSyncEnabled)
        {
            ClipboardStatusText = "Clipboard is empty or unsupported.";
        }
    }

    private void CopyReceivedClipboard()
    {
        var (_, msg) = _controller.CopyPendingReceivedClipboard();
        ClipboardStatusText = msg;
    }

    private bool OnApplyLocalClipboardRequested(string text, uint? revision, string? htmlText) =>
        _writeLocalClipboardAction?.Invoke(text, revision, htmlText) == true;

    private void OnClipboardUpdated(ClipboardSyncSnapshot snap)
    {
        _dispatcher.Invoke(() =>
        {
            HasPendingReceivedClipboard = snap.HasPendingManualCopy;
            OnPropertyChanged(nameof(ClipboardAvailabilityText));
            if (!string.IsNullOrEmpty(snap.LastStatus))
            {
                ClipboardStatusText = snap.LastStatus!;
            }
            RefreshClipboardHistory();
        });
    }

    public void SetTransferNoticeAction(Action<string, string> showNotice)
    {
        _showTransferNoticeAction = showNotice;
    }

    private NotificationFeedSnapshot _latestNotificationFeed = new([], new Dictionary<string, NotificationDeviceStatus>(), false, null);
    private string _notificationStatusBannerText = "Select a paired device to view phone notifications.";
    private string _notificationActionStatusText = string.Empty;
    private bool _hasNotificationTruncatedNotice;
    private Action<string, string>? _showNotificationNoticeAction;
    private long? _lastTrayNotificationTickMs;

    public void SetNotificationNoticeAction(Action<string, string> showNotice)
    {
        _showNotificationNoticeAction = showNotice;
    }

    public bool NotificationMirrorForSelectedDevice
    {
        get
        {
            var dev = _selectedDevice;
            if (dev is null) return false;
            return _desktopSettings.NotificationMirrorDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
        }
        set
        {
            var dev = _selectedDevice;
            if (dev is null) return;
            var list = (_desktopSettings.NotificationMirrorDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            _desktopSettings = _desktopSettings with { NotificationMirrorDeviceIds = list };
            _settingsStore.Save(_desktopSettings);
            _controller.SetNotificationMirrorForDevice(dev.DeviceId, value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(NotificationsEmptyMessage));
            RefreshNotificationStatusPresentation();
            RefreshNotificationsSnapshotCommand.RaiseCanExecuteChanged();
        }
    }

    public bool ShowDesktopNotificationAlerts
    {
        get => _desktopSettings.ShowDesktopNotificationAlerts;
        set
        {
            if (_desktopSettings.ShowDesktopNotificationAlerts == value) return;
            _desktopSettings = _desktopSettings with { ShowDesktopNotificationAlerts = value };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged();
        }
    }

    public bool HideNotificationContent
    {
        get => _desktopSettings.HideNotificationContent;
        set
        {
            if (_desktopSettings.HideNotificationContent == value) return;
            _desktopSettings = _desktopSettings with { HideNotificationContent = value };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged();
            ApplyNotificationFeedSnapshot(_latestNotificationFeed);
        }
    }

    public bool IsNotificationsPaused
    {
        get => _controller.IsNotificationsPaused;
        set
        {
            _controller.SetNotificationsPaused(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(NotificationsPauseButtonText));
            RefreshNotificationStatusPresentation();
        }
    }

    public string NotificationsPauseButtonText => IsNotificationsPaused ? "Resume Mirroring" : "Pause Mirroring";
    public string NotificationStatusBannerText { get => _notificationStatusBannerText; private set => SetProperty(ref _notificationStatusBannerText, value); }
    public string NotificationActionStatusText { get => _notificationActionStatusText; private set => SetProperty(ref _notificationActionStatusText, value); }
    public bool HasNotificationTruncatedNotice { get => _hasNotificationTruncatedNotice; private set => SetProperty(ref _hasNotificationTruncatedNotice, value); }
    public bool HasNotifications => Notifications.Count > 0;
    public string NotificationsEmptyMessage => NotificationMirrorForSelectedDevice
        ? "No active notifications from connected phones."
        : "Enable notification mirroring for your phone to view live notifications here.";

    private void DismissNotification(string? notificationId)
    {
        if (string.IsNullOrWhiteSpace(notificationId)) return;
        var (_, err) = _controller.DismissNotification(notificationId);
        NotificationActionStatusText = err ?? "Dismissal sent to phone...";
    }

    private void MarkNotificationRead(string? notificationId)
    {
        if (string.IsNullOrWhiteSpace(notificationId)) return;
        var (_, err) = _controller.MarkNotificationAsRead(notificationId);
        NotificationActionStatusText = err ?? "Marking notification as read on phone...";
    }

    private void DismissAllNotifications()
    {
        var dev = _selectedDevice;
        if (dev is null) return;
        var (queued, chunks, err) = _controller.DismissAllNotifications(dev.DeviceId);
        NotificationActionStatusText = err ?? (queued > 0 ? $"Sent dismiss all for {queued} notification(s) ({chunks} chunk(s))." : "No dismissible notifications to clear.");
    }

    private void ClearNotificationFeed()
    {
        _controller.ClearNotificationFeed(null);
        NotificationActionStatusText = "Cleared Windows notification feed (phone notifications unchanged).";
    }

    private void RefreshNotificationsSnapshot()
    {
        var dev = _selectedDevice;
        if (dev is null) return;
        NotificationActionStatusText = _controller.RequestNotificationSnapshot(dev.DeviceId)
            ? $"Requested notification snapshot from {dev.DeviceName}."
            : "Snapshot request unavailable right now (check connection and phone permission).";
    }

    private void OnNotificationsUpdated(NotificationFeedSnapshot feed) =>
        _dispatcher.Invoke(() => ApplyNotificationFeedSnapshot(feed));

    private void OnNotificationAlertRequested(NotificationAlertEvent alert) =>
        _dispatcher.Invoke(() =>
        {
            if (!_desktopSettings.ShowDesktopNotificationAlerts || IsNotificationsPaused) return;
            var nowTick = Environment.TickCount64;
            if (_lastTrayNotificationTickMs is { } lastTick && nowTick - lastTick < 1500) return;
            _lastTrayNotificationTickMs = nowTick;

            var hideContent = _desktopSettings.HideNotificationContent ||
                              (string.IsNullOrWhiteSpace(alert.Title) && string.IsNullOrWhiteSpace(alert.Text));
            if (hideContent)
            {
                _showNotificationNoticeAction?.Invoke(alert.AppName, "New phone notification (content hidden)");
            }
            else
            {
                var singleLineText = alert.Text?
                    .Replace("\r\n", "\n", StringComparison.Ordinal)
                    .Replace("\n", " • ", StringComparison.Ordinal);
                var body = string.Join(" — ", new[] { alert.Title, singleLineText }.Where(s => !string.IsNullOrWhiteSpace(s)));
                if (body.Length > 180) body = body[..177] + "...";
                _showNotificationNoticeAction?.Invoke(alert.AppName, string.IsNullOrWhiteSpace(body) ? "New notification" : body);
            }
        });

    private void ApplyNotificationFeedSnapshot(NotificationFeedSnapshot feed)
    {
        _latestNotificationFeed = feed;
        var deviceNames = Devices.ToDictionary(d => d.DeviceId, d => d.DeviceName, StringComparer.Ordinal);
        var hideLocal = _desktopSettings.HideNotificationContent;

        Notifications.Clear();
        foreach (var item in feed.Items)
        {
            var devName = deviceNames.TryGetValue(item.DeviceId, out var name) ? name : item.DeviceId[..Math.Min(12, item.DeviceId.Length)];
            var hideOnPhone = feed.DeviceStatuses.TryGetValue(item.DeviceId, out var devStatus) && devStatus.HideContentOnAndroid;
            var redacted = hideLocal || (hideOnPhone && string.IsNullOrEmpty(item.Title) && string.IsNullOrEmpty(item.Text));
            var titleDisplay = redacted
                ? "Notification content hidden"
                : (!string.IsNullOrWhiteSpace(item.Title) ? item.Title! : item.AppName);
            var textDisplay = redacted
                ? "Enable content visibility on both devices to preview message text."
                : (!string.IsNullOrWhiteSpace(item.Text) ? item.Text! : (!string.IsNullOrWhiteSpace(item.SubText) ? item.SubText! : "Notification received"));
            var subTextDisplay = redacted ? null : item.SubText;
            var isPending = item.DismissState is NotificationDismissState.PendingAck or NotificationDismissState.AwaitingRemoval;
            var isFailed = item.DismissState == NotificationDismissState.Failed;
            var stateText = item.DismissState switch
            {
                NotificationDismissState.PendingAck => string.Equals(item.PendingAction, "mark_read", StringComparison.Ordinal)
                    ? "Marking as read..."
                    : "Waiting for phone...",
                NotificationDismissState.AwaitingRemoval => string.Equals(item.PendingAction, "mark_read", StringComparison.Ordinal)
                    ? "Marking as read..."
                    : "Dismissing on phone...",
                NotificationDismissState.Failed => item.DismissFailureReason ?? "Action failed on phone.",
                _ => null
            };

            Notifications.Add(new NotificationItemView(
                Id: item.Id,
                DeviceId: item.DeviceId,
                NotificationKey: item.NotificationKey,
                DeviceName: devName,
                AppName: item.AppName,
                TitleDisplay: titleDisplay,
                TextDisplay: textDisplay,
                SubTextDisplay: subTextDisplay,
                TimestampDisplay: item.PostedAtUtc.ToLocalTime().ToString("g"),
                CanDismiss: item.CanDismiss,
                IsDismissPending: isPending,
                IsDismissFailed: isFailed,
                DismissStateText: stateText,
                DismissState: item.DismissState));
        }

        OnPropertyChanged(nameof(HasNotifications));
        OnPropertyChanged(nameof(NotificationsEmptyMessage));
        OnPropertyChanged(nameof(IsNotificationsPaused));
        OnPropertyChanged(nameof(NotificationsPauseButtonText));
        RefreshNotificationStatusPresentation();
        DismissAllNotificationsCommand.RaiseCanExecuteChanged();
        ClearNotificationFeedCommand.RaiseCanExecuteChanged();
        RefreshNotificationsSnapshotCommand.RaiseCanExecuteChanged();
    }

    private void RefreshNotificationStatusPresentation()
    {
        var dev = _selectedDevice;
        if (dev is null)
        {
            NotificationStatusBannerText = "Select a paired Android device to manage notification mirroring.";
            HasNotificationTruncatedNotice = false;
            return;
        }

        if (!NotificationMirrorForSelectedDevice)
        {
            NotificationStatusBannerText = $"Notification mirroring is turned off on this PC for {dev.DeviceName}.";
            HasNotificationTruncatedNotice = false;
            return;
        }

        if (IsNotificationsPaused)
        {
            NotificationStatusBannerText = "Notification mirroring is paused on Windows (removals still sync).";
            HasNotificationTruncatedNotice = false;
            return;
        }

        if (!_latestNotificationFeed.DeviceStatuses.TryGetValue(dev.DeviceId, out var status))
        {
            NotificationStatusBannerText = dev.IsAuthenticatedOnline
                ? $"Connected to {dev.DeviceName} — waiting for notification status..."
                : $"{dev.DeviceName} is offline. Notifications stay available briefly before expiring.";
            HasNotificationTruncatedNotice = false;
            return;
        }

        HasNotificationTruncatedNotice = status.TruncatedBeyondCap;
        NotificationStatusBannerText = status.Status switch
        {
            NotificationMirrorStatuses.Connected => $"Live notification sync active with {dev.DeviceName}" + (status.HideContentOnAndroid ? " (phone redacting content)." : "."),
            NotificationMirrorStatuses.Paused => $"Paused on {dev.DeviceName} (new notifications held; removals continue).",
            NotificationMirrorStatuses.PermissionDenied => $"Grant Notification Access on {dev.DeviceName} in Nexus Android Settings to mirror notifications.",
            NotificationMirrorStatuses.ListenerDisconnected => $"Notification listener temporarily unbound on {dev.DeviceName}; attempting recovery.",
            NotificationMirrorStatuses.Disabled => $"Notification mirroring is turned off on {dev.DeviceName}.",
            "unsupported" => $"{dev.DeviceName} does not advertise notifications.v1 support.",
            "disconnected" => $"{dev.DeviceName} is offline — dismiss disabled; cached feed expires after 15 minutes.",
            _ => $"Status for {dev.DeviceName}: {status.Status}"
        };
    }

    public string SelectedBatchSummaryText
    {
        get
        {
            if (SelectedFilesToSend.Count == 0) return "No files selected (drag & drop or browse)";
            var total = SelectedFilesToSend.Sum(f => f.SizeBytes);
            return $"{SelectedFilesToSend.Count} file(s) selected • Total {FormatBytes(total)}";
        }
    }

    public bool HasSelectedFiles => SelectedFilesToSend.Count > 0;
    public double BatchProgressPercent { get => _batchProgressPercent; private set => SetProperty(ref _batchProgressPercent, value); }
    public string BatchProgressText { get => _batchProgressText; private set => SetProperty(ref _batchProgressText, value); }
    public bool HasBatchProgress { get => _hasBatchProgress; private set => SetProperty(ref _hasBatchProgress, value); }
    public string? PendingIncomingBatchId { get => _pendingIncomingBatchId; private set { if (SetProperty(ref _pendingIncomingBatchId, value)) OnPropertyChanged(nameof(HasPendingIncomingBatch)); } }
    public bool HasPendingIncomingBatch => !string.IsNullOrEmpty(_pendingIncomingBatchId);

    public string? SelectedFileToSendPath
    {
        get => _selectedFileToSendPath;
        set
        {
            if (SetProperty(ref _selectedFileToSendPath, value))
            {
                SendSelectedFileCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ReceiveDestinationDirectory
    {
        get => _receiveDestinationDirectory;
        set => SetProperty(ref _receiveDestinationDirectory, value);
    }

    public string? FileTransferStatusText
    {
        get => _fileTransferStatusText;
        private set => SetProperty(ref _fileTransferStatusText, value);
    }

    public FileTransferViewItem? PendingIncomingOffer
    {
        get => _pendingIncomingOffer;
        private set
        {
            if (SetProperty(ref _pendingIncomingOffer, value))
            {
                OnPropertyChanged(nameof(HasPendingIncomingOffer));
            }
        }
    }

    public bool HasPendingIncomingOffer => _pendingIncomingOffer is not null;

    public void SetFilePickers(Func<string?> pickFile, Func<string?> pickFolder)
    {
        _pickFilesAction = () =>
        {
            var single = pickFile();
            return string.IsNullOrWhiteSpace(single) ? [] : [single];
        };
        _pickFolderAction = pickFolder;
    }

    public void SetMultiFilePickers(Func<IReadOnlyList<string>> pickFiles, Func<string?> pickFolder)
    {
        _pickFilesAction = pickFiles;
        _pickFolderAction = pickFolder;
    }

    public void AddFilesToSend(IEnumerable<string> paths)
    {
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (Directory.Exists(raw))
            {
                var dev = _selectedDevice;
                if (dev is { IsAuthenticatedOnline: true })
                {
                    var (queued, errs) = _controller.EnqueueFolder(dev.DeviceId, raw);
                    FileTransferStatusText = queued > 0
                        ? $"Queued {queued} item(s) from folder '{Path.GetFileName(raw)}' for {dev.DeviceName}."
                        : (errs.FirstOrDefault() ?? "No transferable items found in dropped folder.");
                }
                else
                {
                    FileTransferStatusText = "Connect to a paired Android device before dropping a folder.";
                }
                continue;
            }
            if (!File.Exists(raw)) continue;
            var full = Path.GetFullPath(raw);
            if (SelectedFilesToSend.Any(f => string.Equals(f.FullPath, full, StringComparison.OrdinalIgnoreCase))) continue;
            try
            {
                var fi = new FileInfo(full);
                SelectedFilesToSend.Add(new SelectedFileItem(full, fi.Name, fi.Length, FormatBytes(fi.Length)));
            }
            catch { }
        }
        SelectedFileToSendPath = SelectedFilesToSend.FirstOrDefault()?.FullPath;
        OnPropertyChanged(nameof(SelectedBatchSummaryText));
        OnPropertyChanged(nameof(HasSelectedFiles));
        SendSelectedFileCommand.RaiseCanExecuteChanged();
        ClearSelectedFilesCommand.RaiseCanExecuteChanged();
    }

    private void PickFileToSend()
    {
        var paths = _pickFilesAction?.Invoke();
        if (paths is { Count: > 0 })
        {
            AddFilesToSend(paths);
        }
    }

    private void PickFolderToSend()
    {
        var dev = _selectedDevice;
        if (dev is null || !dev.IsAuthenticatedOnline)
        {
            FileTransferStatusText = "Connect to a paired Android device before sending a folder.";
            return;
        }
        var folder = _pickFolderAction?.Invoke();
        if (string.IsNullOrWhiteSpace(folder)) return;
        var (queued, errs) = _controller.EnqueueFolder(dev.DeviceId, folder);
        FileTransferStatusText = queued > 0
            ? $"Queued {queued} item(s) from folder '{Path.GetFileName(folder)}' for {dev.DeviceName}."
            : (errs.FirstOrDefault() ?? "No transferable items found in selected folder.");
    }

    private void ClearSelectedFiles()
    {
        SelectedFilesToSend.Clear();
        SelectedFileToSendPath = null;
        OnPropertyChanged(nameof(SelectedBatchSummaryText));
        OnPropertyChanged(nameof(HasSelectedFiles));
        SendSelectedFileCommand.RaiseCanExecuteChanged();
        ClearSelectedFilesCommand.RaiseCanExecuteChanged();
    }

    private void RemoveSelectedFile(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        var item = SelectedFilesToSend.FirstOrDefault(f => string.Equals(f.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (item is not null) SelectedFilesToSend.Remove(item);
        SelectedFileToSendPath = SelectedFilesToSend.FirstOrDefault()?.FullPath;
        OnPropertyChanged(nameof(SelectedBatchSummaryText));
        OnPropertyChanged(nameof(HasSelectedFiles));
        SendSelectedFileCommand.RaiseCanExecuteChanged();
        ClearSelectedFilesCommand.RaiseCanExecuteChanged();
    }

    private void PickReceiveFolder()
    {
        var folder = _pickFolderAction?.Invoke();
        if (!string.IsNullOrWhiteSpace(folder))
        {
            ReceiveDestinationDirectory = folder;
        }
    }

    public (int Count, IReadOnlyList<string> Errors) QueueExplorerShare(string deviceId, ExplorerShare request)
    {
        if (!_controller.GetAuthenticatedSessions().Any(d => d.DeviceId == deviceId) ||
            !_controller.ListTrustedDevices().Any(d => d.DeviceId == deviceId && d.RevokedAtUtc == null))
            return (0, ["The device is offline or no longer trusted."]);
        return _controller.EnqueueFiles(deviceId, request.Validated().Paths);
    }

    private void SendSelectedFile()
    {
        var dev = _selectedDevice;
        if (dev is null || !dev.IsAuthenticatedOnline) return;
        var paths = SelectedFilesToSend.Count > 0
            ? SelectedFilesToSend.Select(f => f.FullPath).ToList()
            : (!string.IsNullOrWhiteSpace(_selectedFileToSendPath) ? [_selectedFileToSendPath] : new List<string>());
        if (paths.Count == 0) return;

        var (queued, errs) = _controller.EnqueueFiles(dev.DeviceId, paths);
        if (queued > 0)
        {
            FileTransferStatusText = $"Queued {queued} file(s) for {dev.DeviceName}.";
            ClearSelectedFiles();
        }
        else
        {
            FileTransferStatusText = errs.FirstOrDefault() ?? "Unable to queue selected files.";
        }
    }

    private void AcceptFileTransfer(string? transferId)
    {
        if (string.IsNullOrWhiteSpace(transferId)) return;
        _controller.AcceptFileTransfer(transferId, ReceiveDestinationDirectory);
    }

    private void RejectFileTransfer(string? transferId)
    {
        if (string.IsNullOrWhiteSpace(transferId)) return;
        _controller.RejectFileTransfer(transferId, "rejected_by_user");
    }

    private void AcceptIncomingBatch(string? batchId)
    {
        if (string.IsNullOrWhiteSpace(batchId)) return;
        _controller.AcceptIncomingBatch(batchId, ReceiveDestinationDirectory);
    }

    private void RejectIncomingBatch(string? batchId)
    {
        if (string.IsNullOrWhiteSpace(batchId)) return;
        _controller.RejectIncomingBatch(batchId);
    }

    private void CancelFileTransfer(string? transferId)
    {
        if (string.IsNullOrWhiteSpace(transferId)) return;
        _controller.CancelFileTransfer(transferId, "cancelled_by_user");
    }

    private void CancelAllTransfers() => _controller.CancelAllTransfers();

    private void RemoveQueuedTransfer(string? queueId)
    {
        if (string.IsNullOrWhiteSpace(queueId)) return;
        _controller.RemoveQueuedTransfer(queueId);
    }

    private void RetryTransfer(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        if (!_controller.RetryTransfer(id))
        {
            FileTransferStatusText = "Cannot retry: source file is no longer accessible or device is offline.";
        }
    }

    private void PauseTransfer(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        _controller.PauseTransfer(id);
    }

    private void ResumeTransfer(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        if (!_controller.ResumeTransfer(id))
        {
            FileTransferStatusText = "Cannot resume: source file is unavailable or transfer is not resumable.";
        }
    }

    private void ClearTransferHistory()
    {
        _historyDirty = true;
        _controller.ClearTransferHistory();
    }

    private static void OpenReceivedFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        try
        {
            Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
        }
        catch { }
    }

    private static void OpenReceivedLocation(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        try
        {
            Process.Start("explorer.exe", $"/select,\"{filePath}\"");
        }
        catch { }
    }

    private void OnTransferQueueChanged()
    {
        _dispatcher.Invoke(RefreshTransferQueueAndHistory);
    }

    private bool _historyDirty = true;

    private void RefreshTransferQueueAndHistory()
    {
        var queue = _controller.GetTransferQueue();
        FileTransfers.Clear();
        foreach (var q in queue.Take(50))
        {
            FileTransfers.Add(ToTransferViewItem(q));
        }

        var summary = _controller.GetTransferBatchSummary();
        HasBatchProgress = summary.TotalFiles > 0;
        BatchProgressPercent = summary.Percent;
        BatchProgressText = summary.TotalFiles > 0
            ? $"Batch: {summary.CompletedFiles}/{summary.TotalFiles} files • {FormatBytes(summary.BytesTransferred)} / {FormatBytes(summary.TotalBytes)} ({summary.Percent:F1}%)" +
              (summary.SmoothedSpeedBytesPerSec > 0 ? $" • {FormatBytes(summary.SmoothedSpeedBytesPerSec)}/s" : "") +
              (summary.EtaSeconds is > 0 ? $" • ETA {summary.EtaSeconds}s" : "")
            : string.Empty;

        PendingIncomingOffer = FileTransfers.FirstOrDefault(t => t.IsIncomingOffer);
        PendingIncomingBatchId = FileTransfers.Count(t => t.IsIncomingOffer && !string.IsNullOrEmpty(t.BatchId)) > 1
            ? PendingIncomingOffer?.BatchId
            : null;
        CancelAllTransfersCommand.RaiseCanExecuteChanged();

        if (!_historyDirty) return;
        _historyDirty = false;

        TransferHistory.Clear();
        foreach (var h in _controller.GetTransferHistory().Take(50))
        {
            var exists = !string.IsNullOrEmpty(h.SavedFilePath) && File.Exists(h.SavedFilePath);
            var canRetry = h.Direction == FileTransferDirection.WindowsToAndroid &&
                h.FinalStatus is FileTransferState.Failed or FileTransferState.Cancelled or FileTransferState.Rejected or FileTransferState.Interrupted &&
                !string.IsNullOrEmpty(h.SourceFilePath) && File.Exists(h.SourceFilePath);
            TransferHistory.Add(new TransferHistoryViewItem(
                h.TransferId,
                h.FileName,
                FormatBytes(h.FileSizeBytes),
                h.Direction == FileTransferDirection.WindowsToAndroid ? "Sent" : "Received",
                h.PeerDeviceName,
                h.TimestampUtc.ToLocalTime().ToString("g"),
                h.FinalStatus.ToString(),
                CanOpenFile: exists,
                CanOpenFolder: exists,
                CanRetry: canRetry,
                h.SavedFilePath,
                h.ErrorMessage));
        }
    }

    private readonly Dictionary<string, FileTransferState> _lastTransferNotice = new();

    private void OnFileTransferUpdated(FileTransferSnapshot snap)
    {
        _dispatcher.Invoke(() =>
        {
            if (_lastTransferNotice.TryGetValue(snap.TransferId, out var previous) && previous == snap.State) return;
            if (_lastTransferNotice.Count >= 512) _lastTransferNotice.Remove(_lastTransferNotice.Keys.First());
            _lastTransferNotice[snap.TransferId] = snap.State;
            if (!string.IsNullOrEmpty(snap.ClipboardAction))
            {
                if (snap.State == FileTransferState.Completed)
                {
                    ClipboardStatusText = snap.Direction == FileTransferDirection.AndroidToWindows
                        ? "Clipboard image applied from peer."
                        : "Clipboard image sent to peer.";
                }
                else if (snap.State == FileTransferState.Failed)
                {
                    ClipboardStatusText = $"Clipboard transfer failed: {snap.ErrorMessage}";
                    _showTransferNoticeAction?.Invoke("Clipboard Transfer Failed", $"{snap.FileName}: {snap.ErrorMessage}");
                }
                return;
            }
            if (snap.State == FileTransferState.Offered && snap.Direction == FileTransferDirection.AndroidToWindows)
                _showTransferNoticeAction?.Invoke("Incoming file", $"{snap.FileName} · Open Nexus to accept or reject.");
            if (snap.State == FileTransferState.Transferring && (snap.BatchIndex ?? 1) <= 1)
                _showTransferNoticeAction?.Invoke("Transfer started", snap.FileName);
            if (snap.State == FileTransferState.Cancelled)
                _showTransferNoticeAction?.Invoke("Transfer cancelled", snap.FileName);
            if (snap.State is FileTransferState.Completed or FileTransferState.Failed or FileTransferState.Cancelled or FileTransferState.Rejected or FileTransferState.Interrupted)
            {
                _historyDirty = true;
            }
            if (snap.State == FileTransferState.Completed)
            {
                if (snap.Direction == FileTransferDirection.AndroidToWindows &&
                    CopyReceivedFilesToClipboard &&
                    !string.IsNullOrEmpty(snap.FinalFilePath))
                {
                    _writeLocalClipboardFilesAction?.Invoke([snap.FinalFilePath]);
                }
                FileTransferStatusText = $"Completed: {snap.FileName}";
                var verb = snap.Direction == FileTransferDirection.AndroidToWindows ? "Received" : "Sent";
                if (snap.BatchTotalFiles > 1)
                {
                    var entries = _controller.GetTransferQueue().Where(f => f.BatchId == snap.BatchId).ToList();
                    if (entries.Count == snap.BatchTotalFiles && entries.All(f => f.State is FileTransferState.Completed or FileTransferState.Failed or FileTransferState.Cancelled or FileTransferState.Rejected or FileTransferState.Interrupted))
                        _showTransferNoticeAction?.Invoke("Batch finished", $"{entries.Count(f => f.State == FileTransferState.Completed)} of {entries.Count} files completed.");
                }
                else _showTransferNoticeAction?.Invoke($"File {verb}", $"{snap.FileName} ({FormatBytes(snap.TotalBytes)})");
            }
            else if (snap.State == FileTransferState.Failed)
            {
                FileTransferStatusText = $"Failed ({snap.FileName}): {snap.ErrorMessage}";
                _showTransferNoticeAction?.Invoke("File Transfer Failed", $"{snap.FileName}: {snap.ErrorMessage}");
            }
        });
    }

    private static FileTransferViewItem ToTransferViewItem(QueuedTransferView q)
    {
        var pct = q.TotalBytes > 0
            ? Math.Clamp(q.BytesTransferred * 100.0 / q.TotalBytes, 0.0, 100.0)
            : (q.State == FileTransferState.Completed ? 100.0 : 0.0);
        var dirLabel = q.Direction == FileTransferDirection.WindowsToAndroid ? $"To {q.PeerDeviceName}" : $"From {q.PeerDeviceName}";
        var ext = Path.GetExtension(q.FileName).TrimStart('.').ToUpperInvariant();
        var fileType = string.IsNullOrEmpty(ext) ? "FILE" : ext;
        var progressText = $"{FormatBytes(q.BytesTransferred)} / {FormatBytes(q.TotalBytes)} ({pct:F1}%)";
        var speedText = q.SmoothedSpeedBytesPerSec > 0
            ? $"{FormatBytes(q.SmoothedSpeedBytesPerSec)}/s" + (q.EtaSeconds is > 0 ? $" • ETA {q.EtaSeconds}s" : "")
            : q.State.ToString();
        var isIncomingOffer = q.Direction == FileTransferDirection.AndroidToWindows && q.State == FileTransferState.Offered;
        var isQueued = q.State == FileTransferState.Queued;
        var isActive = q.State is FileTransferState.Offered or FileTransferState.Accepted or FileTransferState.Transferring or FileTransferState.Verifying;
        var canPause = q.State is FileTransferState.Queued or FileTransferState.Offered or FileTransferState.Accepted or FileTransferState.Transferring;
        var canResume = q.Direction == FileTransferDirection.WindowsToAndroid &&
            q.State is FileTransferState.Paused or FileTransferState.Disconnected or FileTransferState.Interrupted or FileTransferState.Recovering;
        var canRetry = q.Direction == FileTransferDirection.WindowsToAndroid &&
            q.State is FileTransferState.Failed or FileTransferState.Cancelled or FileTransferState.Rejected;
        var isCompleted = q.State == FileTransferState.Completed && !string.IsNullOrEmpty(q.FinalFilePath);
        var queueLabel = q.TotalInBatch > 1 ? $"#{q.QueuePosition}/{q.TotalInBatch}" : "#1";
        var displayName = string.IsNullOrEmpty(q.RelativePath) ? q.FileName : q.RelativePath;

        return new FileTransferViewItem(
            q.EngineTransferId ?? q.QueueId,
            displayName,
            fileType,
            q.PeerDeviceName,
            dirLabel,
            pct,
            progressText,
            speedText,
            q.State,
            q.State.ToString(),
            queueLabel,
            isIncomingOffer,
            isQueued,
            isActive,
            canPause,
            canResume,
            canRetry,
            isCompleted,
            q.BatchId,
            q.FinalFilePath,
            q.ErrorMessage);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }
}
