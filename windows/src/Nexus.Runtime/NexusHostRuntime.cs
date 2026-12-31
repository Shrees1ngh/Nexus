using System.Collections.Concurrent;
using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using Microsoft.Win32;
using Nexus.Core.Networking;
using Nexus.Core.Protocol;
using Nexus.Host.Clipboard;
using Nexus.Host.Discovery;
using Nexus.Host.Notifications;
using Nexus.Host.Pairing;
using Nexus.Host.Security;
using Nexus.Host.Storage;
using Nexus.Host.Telemetry;
using Nexus.Host.Transfers;
using Nexus.Host.Transport;
using Nexus.Runtime.Audio;
using Nexus.Runtime.Controls;
using Nexus.Runtime.CrossControl;
using Nexus.Runtime.FindPhone;
using Nexus.Runtime.Media;
using Nexus.Runtime.PcDisplay;
using Nexus.Runtime.PcStorage;
using Nexus.Runtime.PhoneStorage;
using Nexus.Runtime.Remote;
using Nexus.Runtime.ScreenMirror;
using Nexus.Runtime.Webcam;

namespace Nexus.Runtime;

/// <summary>
/// Thread-safe, UI-independent Nexus host runtime implementing <see cref="INexusHostController"/>.
/// Coordinates RuntimeOwnershipGuard, DPAPI certificates/identity, SQLite trusted devices,
/// PairingManager, SecureWebSocketHandler, and SupervisedLanHost.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class NexusHostRuntime : INexusHostController
{
    private readonly string _dataDir;
    private readonly Func<IReadOnlyList<IPAddress>>? _getActiveLanIps;
    private readonly Func<string[], Task<WebApplication>>? _customHostStarter;
    private readonly Func<string, Action<string>?, IBlePresenceAdvertiser>? _bleAdvertiserFactory;
    private readonly Action<Action> _runClipboardOperation;
    private readonly Func<uint>? _clipboardRevision;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pendingApprovals = new();

    private RuntimeOwnershipGuard? _ownershipGuard;
    private X509Certificate2? _hostCert;
    private HostIdentityManager? _hostIdentity;
    private TrustedDeviceStore? _deviceStore;
    private TrustedDeviceStore? _stoppedDeviceStore;
    private readonly Channel<string> _logChannel = Channel.CreateBounded<string>(new BoundedChannelOptions(512)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = false
    });
    private Task? _logWriterTask;
    private int _logWriterStarted;
    private PairingQrImageManager? _qrImageManager;
    private PairingManager? _pairingManager;
    private SecureWebSocketHandler? _wsHandler;
    private SupervisedLanHost? _lanHost;
    private IBlePresenceAdvertiser? _bleAdvertiser;
    private CancellationTokenSource? _runtimeCts;
    private int _port = 5443;
    private bool _disposed;

    public NexusHostRuntime(
        string? dataDir = null,
        Func<IReadOnlyList<IPAddress>>? getActiveLanIps = null,
        Func<string[], Task<WebApplication>>? customHostStarter = null,
        Func<string, Action<string>?, IBlePresenceAdvertiser>? bleAdvertiserFactory = null,
        Action<Action>? runClipboardOperation = null,
        Func<uint>? clipboardRevision = null)
    {
        _dataDir = dataDir ?? CertificateManager.GetDefaultDataDir();
        _getActiveLanIps = getActiveLanIps;
        _customHostStarter = customHostStarter;
        _bleAdvertiserFactory = bleAdvertiserFactory;
        _runClipboardOperation = runClipboardOperation ?? (operation => operation());
        _clipboardRevision = clipboardRevision;

        CurrentStatus = new HostStatusSnapshot(
            LifecycleState: HostLifecycleState.Stopped,
            HostDeviceId: string.Empty,
            HostName: Environment.MachineName,
            TlsCertSha256: string.Empty,
            DataDir: _dataDir,
            Port: _port,
            BoundEndpoints: [],
            IsMdnsAdvertising: false,
            AdvertisedEndpoints: [],
            LastError: null);
    }

    public HostStatusSnapshot CurrentStatus { get; private set; }

    public event Action<HostStatusSnapshot>? StatusChanged;
    public event Action? DevicesChanged;
    public event Action<PendingApprovalRequest>? PairingApprovalRequested;
    public event Action<PairingLifecycleEvent>? PairingStateChanged;
    public event Action<string, string, string>? ChatMessageReceived;
    public event Action<string, long>? PongReceived;
    public event Action<string>? LogEmitted;
    public event Action<FileTransferSnapshot>? FileTransferUpdated;
    public event Action? TransferQueueChanged;
    public event Action<ClipboardSyncSnapshot>? ClipboardUpdated;
    public event Func<string, uint?, string?, bool>? ApplyLocalClipboardRequested;
    public event Action<NotificationFeedSnapshot>? NotificationsUpdated;
    public event Action<NotificationAlertEvent>? NotificationAlertRequested;
    public event Action? DeviceTelemetryChanged;
    public event Action? MediaStateChanged;
    public event Action? DeviceControlsChanged;
    public event Action? FindPhoneStateChanged;
    public event Action? CallsChanged;
    public event Action? PcRemoteChanged;
    public event Action<string>? PcFindRequested;
    public event Action? CrossControlStateChanged;
    public event Action<ScreenMirrorStatusSnapshot>? ScreenMirrorStatusChanged;
    public event Action<byte[], int, int, ulong>? ScreenMirrorPreviewFrameReady;
    public event Action? ScreenMirrorPreviewCleared;
    public event Action<PcDisplayStatusSnapshot>? PcDisplayStatusChanged;
    public event Action<WebcamStatusSnapshot>? WebcamStatusChanged;
    public event Action<byte[], int, int, ulong>? WebcamPreviewFrameReady;
    public event Action? WebcamPreviewCleared;
    public event Action<WebcamRemoteState>? WebcamRemoteStateChanged;
    public event Action<WebcamCommandAck>? WebcamCommandAckReceived;
    public event Action<string>? WebcamPhoneSessionStarted;
    public event Action<AudioBridgeStatusSnapshot>? AudioBridgeStatusChanged;
    public event Action<string>? PhoneStorageStateChanged;
    public event Action<ClipboardCopyReadyEvent>? PhoneStorageClipboardCopyReady;
    public Stream? OpenGalleryVideo(string device, string item) => _phoneGalleryEngine?.OpenVideo(device, item);
    public event Action<(string Device, string Item)>? GalleryThumbnailChanged;
    public event Action<string>? PhoneGalleryStateChanged;
    public event Action<PhoneGalleryPreviewReadyEvent>? PhoneGalleryPreviewReady;
    public event Action<PhoneGalleryShareReadyEvent>? PhoneGalleryShareReady;

    private FileTransferEngine? _fileTransferEngine;
    private TransferHistoryStore? _transferHistoryStore;
    private TransferCheckpointStore? _transferCheckpointStore;
    private TransferQueueManager? _transferQueueManager;
    private ClipboardSyncEngine? _clipboardSyncEngine;
    private EncryptedClipboardHistoryStore? _clipboardHistoryStore;
    private NotificationSyncEngine? _notificationSyncEngine;
    private DeviceTelemetryEngine? _deviceTelemetryEngine;
    private MediaControlsEngine? _mediaControlsEngine;
    private DeviceControlsEngine? _deviceControlsEngine;
    private FindPhoneEngine? _findPhoneEngine;
    private Calls.CallsAudioCoordinator? _callsAudioCoordinator;
    private Calls.CallsEngine? _callsEngine;
    private PcRemoteEngine? _pcRemoteEngine;
    private CrossControlService? _crossControlService;
    private ScreenMirrorService? _screenMirrorService;
    private PcDisplayCastService? _pcDisplayCastService;
    private WebcamStreamingService? _webcamStreamingService;
    private AudioBridgeService? _audioBridgeService;
    private PhoneStorageEngine? _phoneStorageEngine;
    private PhoneGalleryEngine? _phoneGalleryEngine;
    private PcStorageEngine? _pcStorageEngine;
    private HostTelemetryPublisher? _hostTelemetryPublisher;
    private readonly HashSet<string> _connectedPeerIds = new(StringComparer.Ordinal);
    private readonly object _peerTrackingLock = new();

    public async Task<bool> StartAsync(int port = 5443, CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct);
        try
        {
            if (_disposed) return false;
            if (_lanHost is not null)
            {
                return CurrentStatus.LifecycleState is HostLifecycleState.Running or HostLifecycleState.PausedNoLan;
            }

            try { _hostTelemetryPublisher?.Dispose(); } catch { }
            _hostTelemetryPublisher = null;
            try { _webcamStreamingService?.Dispose(); } catch { }
            _webcamStreamingService = null;
            try { _audioBridgeService?.Dispose(); } catch { }
            _audioBridgeService = null;

            _port = port;
            EmitLog($"Starting Nexus host runtime on port {port}...");

            if (!RuntimeOwnershipGuard.TryAcquire(_dataDir, out var guard, out var ownershipError))
            {
                EmitLog(ownershipError ?? "Another Nexus host instance is already running.");
                PublishStatus(HostLifecycleState.BindFailed, ownershipError);
                return false;
            }

            _ownershipGuard = guard;
            try
            {
                _hostCert = CertificateManager.LoadOrCreateCertificate(_dataDir);
                _hostIdentity = HostIdentityManager.LoadOrCreate(_dataDir);
                var fingerprint = CertificateManager.ComputeSha256Fingerprint(_hostCert);
                _stoppedDeviceStore = null;
                _deviceStore = new TrustedDeviceStore(Path.Combine(_dataDir, "nexus.db"));
                _qrImageManager = new PairingQrImageManager(_dataDir);

                _pairingManager = new PairingManager(
                    _hostIdentity,
                    Environment.MachineName,
                    fingerprint,
                    _deviceStore,
                    HandlePairingApprovalAsync,
                    onSessionClosed: id =>
                    {
                        _qrImageManager?.Cleanup(id);
                        RaiseSafe(PairingStateChanged, new PairingLifecycleEvent(id, "Closed"));
                    });

                _wsHandler = new SecureWebSocketHandler(
                    _hostIdentity.DeviceId,
                    Environment.MachineName,
                    fingerprint,
                    _deviceStore,
                    _pairingManager,
                    log: EmitLog);

                _wsHandler.SessionsChanged += () =>
                {
                    var sessions = _wsHandler?.GetAuthenticatedSessions() ?? [];
                    var currentPeers = sessions
                        .Select(s => s.DeviceId)
                        .ToHashSet(StringComparer.Ordinal);
                    List<string> connectedNow;
                    List<string> disconnectedNow;
                    lock (_peerTrackingLock)
                    {
                        connectedNow = currentPeers.Where(id => !_connectedPeerIds.Contains(id)).ToList();
                        disconnectedNow = _connectedPeerIds.Where(id => !currentPeers.Contains(id)).ToList();
                        _connectedPeerIds.Clear();
                        foreach (var id in currentPeers) _connectedPeerIds.Add(id);
                    }
                    foreach (var id in disconnectedNow)
                    {
                        InvalidateStorage(id);
                        _transferQueueManager?.OnPeerDisconnected(id);
                        _clipboardSyncEngine?.OnPeerDisconnected(id);
                        _notificationSyncEngine?.OnPeerDisconnected(id);
                        _deviceTelemetryEngine?.OnPeerDisconnected(id);
                        _mediaControlsEngine?.OnPeerDisconnected(id);
                        _deviceControlsEngine?.OnPeerDisconnected(id);
                        _findPhoneEngine?.OnDeviceDisconnected(id);
                        _callsEngine?.OnPeerDisconnected(id);
                        _pcRemoteEngine?.OnDeviceDisconnected(id);
                        _screenMirrorService?.OnPeerDisconnected(id);
                        _pcDisplayCastService?.OnPeerDisconnected(id);
                        _webcamStreamingService?.OnPeerDisconnected(id);
                        _audioBridgeService?.OnPeerDisconnected(id);
                        _phoneStorageEngine?.OnPeerDisconnected(id);
                        _phoneGalleryEngine?.OnPeerDisconnected(id);
                    }
                    foreach (var id in connectedNow)
                    {
                        _transferQueueManager?.OnPeerConnected(id);
                        _webcamStreamingService?.OnPeerConnected(id);
                    }
                    foreach (var session in sessions.OrderByDescending(s => s.ConnectedAtUtc)
                        .ThenBy(s => s.SessionId, StringComparer.Ordinal).DistinctBy(s => s.DeviceId))
                    {
                        _clipboardSyncEngine?.OnPeerConnected(session.DeviceId, session.Capabilities, session.SessionId);
                        _notificationSyncEngine?.OnPeerConnected(session.DeviceId, session.Capabilities ?? [], session.SessionId);
                        _deviceTelemetryEngine?.OnPeerConnected(session.DeviceId, session.Capabilities ?? [], session.SessionId);
                        _mediaControlsEngine?.OnPeerConnected(session.DeviceId, session.Capabilities ?? [], session.SessionId);
                        _deviceControlsEngine?.OnPeerConnected(session.DeviceId, session.Capabilities ?? [], session.SessionId);
                        _findPhoneEngine?.OnDeviceSessionConnected(session.DeviceId, session.SessionId, session.Capabilities ?? []);
                        _callsEngine?.OnPeerConnected(session.DeviceId, session.Capabilities ?? [], session.SessionId, session.DeviceName);
                        _pcRemoteEngine?.OnDeviceSessionConnected(session.DeviceId, session.SessionId, session.Capabilities ?? []);
                        _pcDisplayCastService?.OnDeviceSessionConnected(session.DeviceId, session.Capabilities ?? []);
                        _phoneStorageEngine?.OnPeerConnected(session.DeviceId, session.Capabilities ?? [], session.SessionId);
                        _phoneGalleryEngine?.OnPeerConnected(session.DeviceId, session.Capabilities ?? [], session.SessionId);
                        InvalidateStorage(session.DeviceId, unlessSession: session.SessionId);
                    }
                    RaiseSafe(DevicesChanged);
                };
                _wsHandler.ChatMessageReceived += (devId, sender, text) => RaiseSafe(ChatMessageReceived, devId, sender, text);
                _wsHandler.SessionAuthenticated += (devId, sessId) => _hostTelemetryPublisher?.SendTo(devId, sessId);
                _wsHandler.PongReceived += (devId, rtt) => RaiseSafe(PongReceived, devId, rtt);

                _transferCheckpointStore = new TransferCheckpointStore(_dataDir);
                _fileTransferEngine = new FileTransferEngine(
                    sendControlMessage: (devId, msgType, payload) => _wsHandler?.SendControlMessageToDevice(devId, msgType, payload) ?? false,
                    isDeviceAuthorized: devId => _wsHandler?.IsDeviceConnectedAndTrusted(devId) ?? false,
                    log: EmitLog,
                    checkpointStore: _transferCheckpointStore);
                _transferHistoryStore = new TransferHistoryStore(_dataDir);
                _transferQueueManager = new TransferQueueManager(
                    _fileTransferEngine,
                    _transferHistoryStore,
                    resolvePeerName: devId => _deviceStore?.GetDevice(devId)?.DeviceName ?? devId,
                    checkpointStore: _transferCheckpointStore,
                    isClipboardAutoReceiveEnabled: devId => _clipboardSyncEngine?.IsAutoReceiveEnabledForDevice(devId) ?? false);
                _transferQueueManager.QueueChanged += () => RaiseSafe(TransferQueueChanged);
                _fileTransferEngine.TransferUpdated += snap =>
                {
                    if (snap.Direction == FileTransferDirection.AndroidToWindows &&
                        snap.State == FileTransferState.Offered &&
                        _phoneStorageEngine is not null &&
                        _phoneStorageEngine.TryBindIncomingTransferDestination(snap, out var destDir) &&
                        !string.IsNullOrWhiteSpace(destDir))
                    {
                        _fileTransferEngine?.AcceptIncomingOffer(snap.TransferId, destDir);
                    }
                    if (snap.Direction == FileTransferDirection.AndroidToWindows &&
                        snap.State == FileTransferState.Offered &&
                        _phoneGalleryEngine is not null &&
                        _phoneGalleryEngine.TryBindIncomingTransferDestination(snap, out var galleryDest) &&
                        !string.IsNullOrWhiteSpace(galleryDest))
                    {
                        _fileTransferEngine?.AcceptIncomingOffer(snap.TransferId, galleryDest);
                    }
                    _phoneStorageEngine?.OnTransferUpdated(snap);
                    _phoneGalleryEngine?.OnTransferUpdated(snap);
                    RaiseSafe(FileTransferUpdated, snap);
                };
                try { _fileTransferEngine.CleanupStalePartialFiles(TimeSpan.FromDays(7)); } catch { }
                _wsHandler.FileTransferMessageReceived += (devId, msgType, payload) =>
                    _fileTransferEngine?.HandleControlMessage(devId, msgType, payload);
                _clipboardHistoryStore = new EncryptedClipboardHistoryStore(_dataDir);
                _clipboardSyncEngine = new ClipboardSyncEngine(
                    localDeviceId: _hostIdentity.DeviceId,
                    sendControlMessage: (devId, sessionId, msgType, payload) =>
                        _wsHandler is { } handler && handler.WithCurrentClipboardSession(devId, sessionId,
                            () => handler.SendControlMessageToDevice(devId, msgType, payload, sessionId)),
                    isDeviceAuthorized: devId => _wsHandler?.IsDeviceConnectedAndTrusted(devId) ?? false,
                    applyLocalClipboard: (text, revision, html) =>
                    {
                        var ok = ApplyLocalClipboardRequested?.Invoke(text, revision, html) ?? false;
                        if (ok) _clipboardHistoryStore?.AddIfEnabled(text, "Received", "peer", isSensitive: false, htmlText: html);
                        return ok;
                    },
                    log: EmitLog);
                _clipboardSyncEngine.ClipboardUpdated += snap => RaiseSafe(ClipboardUpdated, snap);
                _wsHandler.ClipboardMessageReceived += (devId, sessionId, msgType, payload) =>
                {
                    var handler = _wsHandler;
                    var engine = _clipboardSyncEngine;
                    var revision = _clipboardRevision?.Invoke();
                    var receivedAt = Environment.TickCount64;
                    bool Commit(Func<bool> operation) =>
                        handler?.WithCurrentClipboardSession(devId, sessionId, operation) == true;
                    _runClipboardOperation(() =>
                    {
                        if (Environment.TickCount64 - receivedAt >= ClipboardSyncEngine.PendingLifetime.TotalMilliseconds) return;
                        engine?.HandleControlMessage(devId, msgType, payload, () => Commit(() => true), revision, Commit, sessionId);
                    });
                };
                _notificationSyncEngine = new NotificationSyncEngine(
                    sendRawEnvelope: (devId, sessionId, rawJson) =>
                        _wsHandler is { } handler && handler.WithCurrentNotificationSession(devId, sessionId,
                            () => handler.SendRawEnvelopeToDevice(devId, rawJson, sessionId)),
                    log: EmitLog);
                _notificationSyncEngine.NotificationsUpdated += snap => RaiseSafe(NotificationsUpdated, snap);
                _notificationSyncEngine.AlertRequested += alert => RaiseSafe(NotificationAlertRequested, alert);
                _wsHandler.NotificationMessageReceived += (devId, sessionId, msgType, envId, replyTo, payload, utf8Bytes) =>
                    _notificationSyncEngine?.HandleIncomingControlMessage(devId, sessionId, msgType, envId, replyTo, payload, utf8Bytes);
                _deviceTelemetryEngine = new DeviceTelemetryEngine(
                    sendRawEnvelope: (devId, sessionId, rawJson) =>
                        _wsHandler is { } handler && handler.WithCurrentTelemetrySession(devId, sessionId,
                            () => handler.SendTelemetryEnvelopeToDevice(devId, rawJson, sessionId)),
                    log: EmitLog);
                _deviceTelemetryEngine.DeviceTelemetryChanged += () => RaiseSafe(DeviceTelemetryChanged);
                _wsHandler.DeviceTelemetryMessageReceived += (devId, sessionId, msgType, payload, utf8Bytes) =>
                    _deviceTelemetryEngine?.HandleIncomingControlMessage(devId, sessionId, msgType, payload, utf8Bytes);
                _mediaControlsEngine = new MediaControlsEngine(
                    sendRawEnvelope: (devId, sessionId, rawJson) =>
                        _wsHandler is { } handler && handler.WithCurrentMediaSession(devId, sessionId,
                            () => handler.SendMediaEnvelopeToDevice(devId, rawJson, sessionId)),
                    log: EmitLog);
                _mediaControlsEngine.MediaStateChanged += () => RaiseSafe(MediaStateChanged);
                _wsHandler.MediaMessageReceived += (devId, sessionId, msgType, envId, replyTo, payload, utf8Bytes) =>
                    _mediaControlsEngine?.HandleIncomingControlMessage(devId, sessionId, msgType, envId, replyTo, payload, utf8Bytes);
                _deviceControlsEngine = new DeviceControlsEngine(
                    sendRawEnvelope: (devId, sessionId, rawJson) =>
                        _wsHandler is { } handler && handler.WithCurrentDeviceControlsSession(devId, sessionId,
                            () => handler.SendDeviceControlsEnvelopeToDevice(devId, rawJson, sessionId)),
                    log: EmitLog);
                _deviceControlsEngine.DeviceControlsChanged += () => RaiseSafe(DeviceControlsChanged);
                _wsHandler.DeviceControlsMessageReceived += (devId, sessionId, msgType, envId, replyTo, payload, utf8Bytes) =>
                    _deviceControlsEngine?.HandleIncomingControlMessage(devId, sessionId, msgType, envId, replyTo, payload, utf8Bytes);
                _findPhoneEngine = new FindPhoneEngine(
                    sendRawEnvelope: (devId, sessionId, rawJson) =>
                        _wsHandler is { } handler && handler.WithCurrentFindPhoneSession(devId, sessionId,
                            () => handler.SendFindPhoneEnvelopeToDevice(devId, rawJson, sessionId)),
                    log: EmitLog);
                _findPhoneEngine.StateChanged += () => RaiseSafe(FindPhoneStateChanged);
                _wsHandler.FindPhoneMessageReceived += (devId, sessionId, msgType, envId, replyTo, payload, utf8Bytes) =>
                    _findPhoneEngine?.HandleIncomingControlMessage(devId, sessionId, msgType, envId, replyTo, payload, utf8Bytes);

                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                {
                    _callsAudioCoordinator = new Calls.CallsAudioCoordinator(EmitLog);
                    _callsAudioCoordinator.Start();
                }
                _callsEngine = new Calls.CallsEngine(
                    sendRawEnvelope: (devId, sessionId, rawJson) =>
                        _wsHandler is { } handler && handler.WithCurrentCallsSession(devId, sessionId,
                            () => handler.SendCallsEnvelopeToDevice(devId, rawJson, sessionId)),
                    log: EmitLog,
                    audioCoordinator: _callsAudioCoordinator);
                _callsEngine.CallsChanged += () => RaiseSafe(CallsChanged);
                _wsHandler.CallsMessageReceived += (devId, sessionId, msgType, envId, replyTo, payload, utf8Bytes) =>
                    _callsEngine?.HandleIncomingControlMessage(devId, sessionId, msgType, envId, replyTo, payload, utf8Bytes);

                _pcRemoteEngine = new PcRemoteEngine(
                    sendRawEnvelope: (devId, sessionId, rawJson) =>
                        _wsHandler is { } handler && handler.WithCurrentPcRemoteSession(devId, sessionId,
                            () => handler.SendPcRemoteEnvelopeToDevice(devId, rawJson, sessionId)),
                    hostName: Environment.MachineName,
                    log: EmitLog,
                    endpointHintProvider: () =>
                    {
                        var ips = _getActiveLanIps?.Invoke();
                        return ips is { Count: > 0 } ? $"{ips[0]}:{_port}" : null;
                    });
                _pcRemoteEngine.StateChanged += () => RaiseSafe(PcRemoteChanged);
                _pcRemoteEngine.FindPcRequested += devId => RaiseSafe(PcFindRequested, devId);
                _wsHandler.PcRemoteMessageReceived += (devId, sessionId, msgType, envId, replyTo, payload, utf8Bytes) =>
                    _pcRemoteEngine?.HandleIncomingControlMessage(devId, sessionId, msgType, envId, replyTo, payload, utf8Bytes);
                _crossControlService = new CrossControlService(
                    (devId, sessId, msgType, payload) => _wsHandler?.SendCrossControlEnvelope(devId, sessId, msgType, payload) == true,
                    () => GetAuthenticatedSessions(),
                    EmitLog);
                _crossControlService.StateChanged += () => RaiseSafe(CrossControlStateChanged);
                _wsHandler.CrossControlMessageReceived += (devId, sessId, msgType, payload) =>
                    _crossControlService?.HandleIncomingMessage(devId, sessId, msgType, payload);
                _wsHandler.CrossControlDisconnected += devId =>
                    _crossControlService?.OnSessionDisconnected(devId);
                _wsHandler.DeviceRevoked += devId =>
                {
                    _crossControlService?.OnSessionDisconnected(devId);
                    InvalidateStorage(devId);
                    _fileTransferEngine?.RevokePeer(devId);
                    _clipboardSyncEngine?.SetClipboardSyncEnabledForDevice(devId, false);
                    _clipboardSyncEngine?.OnPeerDisconnected(devId);
                    _notificationSyncEngine?.RevokePeer(devId);
                    _deviceTelemetryEngine?.RevokePeer(devId);
                    _mediaControlsEngine?.RevokePeer(devId);
                    _deviceControlsEngine?.RevokePeer(devId);
                    _findPhoneEngine?.RevokePeer(devId);
                    _callsEngine?.RevokePeer(devId);
                    _pcRemoteEngine?.RevokePeer(devId);
                    _screenMirrorService?.OnDeviceRevoked(devId);
                    _pcDisplayCastService?.OnDeviceRevoked(devId);
                    _webcamStreamingService?.OnDeviceRevoked(devId);
                    _audioBridgeService?.OnPeerDisconnected(devId);
                    _phoneStorageEngine?.RevokePeer(devId);
                    _phoneGalleryEngine?.RevokePeer(devId);
                };

                _webcamStreamingService = new WebcamStreamingService(
                    sendControlMessage: (devId, msgType, payload, sessionId) =>
                        _wsHandler?.SendControlMessageToDevice(devId, msgType, payload, sessionId) ?? false,
                    isDeviceAuthorized: devId => _wsHandler?.IsDeviceConnectedAndTrusted(devId) ?? false,
                    log: EmitLog);
                _webcamStreamingService.StatusChanged += snap => RaiseSafe(WebcamStatusChanged, snap);
                _webcamStreamingService.PreviewFrameReady += (buf, w, h, gen) =>
                {
                    try { WebcamPreviewFrameReady?.Invoke(buf, w, h, gen); } catch { }
                };
                _webcamStreamingService.PreviewCleared += () => RaiseSafe(WebcamPreviewCleared);
                _webcamStreamingService.RemoteStateChanged += rs => RaiseSafe(WebcamRemoteStateChanged, rs);
                _webcamStreamingService.CommandAckReceived += ack => RaiseSafe(WebcamCommandAckReceived, ack);
                _webcamStreamingService.PhoneSessionStarted += devName => RaiseSafe(WebcamPhoneSessionStarted, devName);
                _wsHandler.WebcamMessageReceived += (devId, sessionId, msgType, payload) =>
                    _webcamStreamingService?.HandleControlMessage(devId, sessionId, msgType, payload);

                _audioBridgeService = new AudioBridgeService(
                    sendControlMessage: (devId, msgType, payload, sessionId) =>
                        _wsHandler?.SendControlMessageToDevice(devId, msgType, payload, sessionId) ?? false,
                    isDeviceAuthorized: devId => _wsHandler?.IsDeviceConnectedAndTrusted(devId) ?? false,
                    log: EmitLog);
                _audioBridgeService.StatusChanged += snap => RaiseSafe(AudioBridgeStatusChanged, snap);
                _wsHandler.AudioBridgeMessageReceived += (devId, msgType, payload) =>
                {
                    if (payload.HasValue)
                        _audioBridgeService?.HandleControlMessage(devId, msgType, payload.Value);
                };

                _screenMirrorService = new ScreenMirrorService(
                    sendControlMessage: (devId, msgType, payload, sessionId) =>
                        _wsHandler?.SendControlMessageToDevice(devId, msgType, payload, sessionId) ?? false,
                    isDeviceAuthorized: devId => _wsHandler?.IsDeviceConnectedAndTrusted(devId) ?? false,
                    log: EmitLog);
                _screenMirrorService.StatusChanged += snap =>
                {
                    if (_crossControlService?.GetState().MirrorId is { } active &&
                        (snap.State != ScreenMirrorState.Streaming || snap.SessionId != active))
                        _crossControlService.StopMirrorControl(active);
                    RaiseSafe(ScreenMirrorStatusChanged, snap);
                };
                _screenMirrorService.PreviewFrameReady += (buf, w, h, gen) =>
                {
                    try { ScreenMirrorPreviewFrameReady?.Invoke(buf, w, h, gen); } catch { }
                };
                _screenMirrorService.PreviewCleared += () => RaiseSafe(ScreenMirrorPreviewCleared);
                _wsHandler.ScreenMirrorMessageReceived += (devId, sessionId, msgType, payload) =>
                    _screenMirrorService?.HandleControlMessage(devId, sessionId, msgType, payload);

                _pcDisplayCastService = new PcDisplayCastService(
                    sendControlMessage: (devId, msgType, payload, sessionId) =>
                        _wsHandler?.SendControlMessageToDevice(devId, msgType, payload, sessionId) ?? false,
                    isDeviceAuthorized: devId => _wsHandler?.IsDeviceConnectedAndTrusted(devId) ?? false,
                    canInjectTouch: devId => _pcRemoteEngine?.IsEnabledForDevice(devId) ?? false,
                    log: EmitLog);
                _pcDisplayCastService.StatusChanged += snap => RaiseSafe(PcDisplayStatusChanged, snap);
                _wsHandler.PcDisplayMessageReceived += (devId, sessionId, msgType, payload) =>
                    _pcDisplayCastService?.HandleControlMessage(devId, sessionId, msgType, payload);

                _phoneStorageEngine = new PhoneStorageEngine(
                    sendControlMessage: (devId, sessionId, msgType, payload) =>
                        _wsHandler?.SendControlMessageToDevice(devId, msgType, payload, sessionId) ?? false,
                    log: EmitLog);
                _phoneStorageEngine.StateChanged += devId => RaiseSafe(PhoneStorageStateChanged, devId);
                _phoneStorageEngine.ClipboardCopyReady += evt => RaiseSafe(PhoneStorageClipboardCopyReady, evt);
                _wsHandler.PhoneStorageMessageReceived += (devId, sessionId, msgType, payload) =>
                    _phoneStorageEngine?.HandleIncomingControlMessage(devId, sessionId, msgType, payload);

                _phoneGalleryEngine = new PhoneGalleryEngine(
                    sendControlMessage: (devId, sessionId, msgType, payload) =>
                        _wsHandler?.SendControlMessageToDevice(devId, msgType, payload, sessionId) ?? false,
                    log: EmitLog);
                _phoneGalleryEngine.StateChanged += devId => RaiseSafe(PhoneGalleryStateChanged, devId);
                _phoneGalleryEngine.ThumbnailChanged += item => RaiseSafe(GalleryThumbnailChanged, item);
                _phoneGalleryEngine.PreviewReady += evt => RaiseSafe(PhoneGalleryPreviewReady, evt);
                _phoneGalleryEngine.ShareReady += evt => RaiseSafe(PhoneGalleryShareReady, evt);
                _wsHandler.PhoneGalleryMessageReceived += (devId, sessionId, msgType, payload) =>
                    _phoneGalleryEngine?.HandleIncomingControlMessage(devId, sessionId, msgType, payload);

                _pcStorageEngine = new PcStorageEngine(
                    sendControlMessage: (devId, sessionId, msgType, payload) =>
                        _wsHandler?.SendControlMessageToDevice(devId, msgType, payload, sessionId) ?? false,
                    authorize: AuthorizeStorage,
                    enqueueFiles: (devId, paths, batchId, maxItems, grant) =>
                    {
                        var result = _transferQueueManager?.EnqueueOutgoingFiles(
                            devId,
                            paths,
                            requestedBatchId: batchId,
                            maxItems: maxItems, grant: grant);
                        return result is null
                            ? (0, (IReadOnlyList<string>)["Host transfer queue is not running."])
                            : (result.Value.QueuedCount, (IReadOnlyList<string>)result.Value.Errors);
                    },
                    log: EmitLog);
                _wsHandler.PcStorageMessageReceived += (devId, sessionId, msgType, payload) =>
                    _pcStorageEngine?.HandleIncomingControlMessage(devId, sessionId, msgType, payload);

                _runtimeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _lanHost = new SupervisedLanHost(
                    port,
                    _hostIdentity.DeviceId,
                    Environment.MachineName,
                    _hostCert,
                    _wsHandler,
                    _pairingManager,
                    _qrImageManager,
                    [],
                    _getActiveLanIps,
                    _customHostStarter,
                    EmitLog,
                    _bleAdvertiserFactory,
                    _fileTransferEngine,
                    _webcamStreamingService,
                    _audioBridgeService,
                    _screenMirrorService,
                    _pcDisplayCastService);

                _lanHost.StateChanged += RefreshStatusFromLanHost;
                PublishStatus(HostLifecycleState.Starting, null);

                _hostTelemetryPublisher = new HostTelemetryPublisher(
                    () => _wsHandler?.GetAuthenticatedSessions() ?? [],
                    (devId, msgType, payload, sessionId) =>
                        _wsHandler?.SendControlMessageToDevice(devId, msgType, payload, sessionId) ?? false);

                await _lanHost.StartAsync(_runtimeCts.Token);

                // Long-lived BLE wake beacon owned by NexusHostRuntime (independent of LAN rebind/PausedNoLan).
                _bleAdvertiser = _bleAdvertiserFactory is not null
                    ? _bleAdvertiserFactory(_hostIdentity.DeviceId, EmitLog)
                    : new BlePresenceAdvertiser(_hostIdentity.DeviceId, EmitLog);
                try { _bleAdvertiser.Start(); } catch (Exception bleEx) { EmitLog($"[BLE] Start failed ({bleEx.Message}); LAN remains active."); }
                try { SystemEvents.PowerModeChanged += OnPowerModeChanged; } catch { }

                RefreshStatusFromLanHost();
                RaiseSafe(DevicesChanged);

                return _lanHost.LifecycleState is HostLifecycleState.Running or HostLifecycleState.PausedNoLan;
            }
            catch (Exception ex)
            {
                EmitLog($"Failed to start Nexus host: {ex.Message}");
                await TeardownLockedAsync();
                PublishStatus(HostLifecycleState.BindFailed, ex.Message);
                return false;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            await TeardownLockedAsync();
            PublishStatus(HostLifecycleState.Stopped, null);
            RaiseSafe(DevicesChanged);
            EmitLog("Nexus host stopped.");
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public QrPairingPayload? CreatePairingSession(out string? errorMessage)
    {
        var lanHost = _lanHost;
        var pairingMgr = _pairingManager;
        if (lanHost is null || pairingMgr is null || lanHost.CurrentUrls.Count == 0)
        {
            errorMessage = "Host must be running on an active LAN interface before creating a pairing QR.";
            return null;
        }

        var lanEndpoints = LanAddressFilter.SelectAdvertisableEndpoints(
            lanHost.CurrentUrls,
            _getActiveLanIps?.Invoke() ?? LanAddressFilter.GetActiveSystemLanIpv4Addresses());

        var wssEndpoints = lanEndpoints.Count > 0
            ? lanEndpoints.Select(e => $"wss://{e.Address}:{e.Port}/ws").ToArray()
            : lanHost.CurrentUrls.Select(u => $"{u.TrimEnd('/')}/ws").ToArray();

        var payload = pairingMgr.CreatePairingSession(wssEndpoints);
        errorMessage = null;
        RaiseSafe(PairingStateChanged, new PairingLifecycleEvent(payload.PairingId, "Created"));
        EmitLog($"Pairing session created (ID: {payload.PairingId}, expires in 2 minutes).");
        return payload;
    }

    public bool CancelPairing()
    {
        var cancelled = _pairingManager?.CancelActiveSession() ?? false;
        foreach (var kvp in _pendingApprovals)
        {
            kvp.Value.TrySetResult(false);
        }
        if (cancelled)
        {
            EmitLog("Active pairing session cancelled.");
        }
        return cancelled;
    }

    public bool ApprovePairing(string pairingId)
    {
        if (_pendingApprovals.TryGetValue(pairingId, out var tcs))
        {
            var ok = tcs.TrySetResult(true);
            if (ok)
            {
                RaiseSafe(PairingStateChanged, new PairingLifecycleEvent(pairingId, "Approved"));
                EmitLog($"Pairing approved for session {pairingId}.");
            }
            return ok;
        }
        return false;
    }

    public bool RejectPairing(string pairingId)
    {
        if (_pendingApprovals.TryGetValue(pairingId, out var tcs))
        {
            var ok = tcs.TrySetResult(false);
            if (ok)
            {
                RaiseSafe(PairingStateChanged, new PairingLifecycleEvent(pairingId, "Rejected"));
                EmitLog($"Pairing rejected for session {pairingId}.");
            }
            return ok;
        }
        return false;
    }

    public IReadOnlyList<TrustedDeviceRecord> ListTrustedDevices()
    {
        if (_deviceStore is not null)
        {
            return _deviceStore.ListDevices();
        }
        var dbPath = Path.Combine(_dataDir, "nexus.db");
        if (!File.Exists(dbPath)) return [];
        var store = _stoppedDeviceStore;
        if (store is null)
        {
            lock (_logFileLock)
            {
                store = _stoppedDeviceStore ??= new TrustedDeviceStore(dbPath);
            }
        }
        return store.ListDevices();
    }

    public IReadOnlyList<AuthenticatedSessionInfo> GetAuthenticatedSessions() =>
        _wsHandler?.GetAuthenticatedSessions() ?? [];

    public async Task<DisconnectDeviceOutcome> DisconnectDeviceAsync(string deviceId, CancellationToken ct = default)
    {
        var handler = _wsHandler;
        if (handler is null)
        {
            return new DisconnectDeviceOutcome(false, false, "Host is not running.");
        }

        var disconnect = handler.DisconnectDeviceAsync(deviceId, ct: ct);
        _clipboardSyncEngine?.OnPeerDisconnected(deviceId);
        var outcome = await disconnect;
        if (outcome.Disconnected)
        {
            EmitLog($"Disconnect '{deviceId}': {outcome.Message}");
            RaiseSafe(DevicesChanged);
        }
        return outcome;
    }

    private readonly object _storageLock = new();
    private readonly Dictionary<string, (string Session, StorageGrant Grant)> _storageGrants = [];

    private TrustedDeviceStore StorageStore => _deviceStore ?? new TrustedDeviceStore(Path.Combine(_dataDir, "nexus.db"));

    public StorageAccess GetStorageAccess(string id) => StorageStore.ReadStorageAccess(id);

    private StorageGrant AuthorizeStorage(string id, string session)
    {
        if (!GetAuthenticatedSessions().Any(s => s.DeviceId == id && s.SessionId == session))
            return new(StorageAccess.Off);
        lock (_storageLock)
        {
            var policy = GetStorageAccess(id);
            if (_storageGrants.TryGetValue(id, out var existing))
            {
                if (existing.Session == session && existing.Grant.Access.Enabled == policy.Enabled &&
                    existing.Grant.Access.Removable == policy.Removable &&
                    existing.Grant.Access.Folders.SequenceEqual(policy.Folders)) return existing.Grant;
                existing.Grant.Revoke();
            }
            var grant = new StorageGrant(policy);
            _storageGrants[id] = (session, grant);
            return grant;
        }
    }

    private void InvalidateStorage(string id, string? unlessSession = null)
    {
        StorageGrant grant;
        lock (_storageLock)
        {
            if (!_storageGrants.TryGetValue(id, out var entry) || entry.Session == unlessSession) return;
            _storageGrants.Remove(id);
            grant = entry.Grant;
            grant.Revoke();
        }
        _transferQueueManager?.RevokeStorage(grant);
    }

    public void SetStorageAccess(string id, StorageAccess access)
    {
        var old = GetStorageAccess(id);
        StorageStore.SaveStorageAccess(id, access);
        InvalidateStorage(id);
        var removed = !access.Enabled || old.Removable && !access.Removable ||
            old.Folders.Any(folder => !access.Folders.Contains(folder));
        _wsHandler?.SendControlMessageToDevice(id, MessageTypes.PcStorageListResponse,
            new PhoneStorageListResponsePayload("", null, [], Success: false,
                ErrorCode: removed ? "storage_revoked" : "storage_changed"));
    }

    public bool RevokeDevice(string deviceId)
    {
        var handler = _wsHandler;
        if (handler is null)
        {
            var store = _deviceStore;
            if (store is null)
            {
                lock (_logFileLock)
                {
                    store = _stoppedDeviceStore ??= new TrustedDeviceStore(Path.Combine(_dataDir, "nexus.db"));
                }
            }
            var revokedOffline = store.RevokeDevice(deviceId, DateTimeOffset.UtcNow);
            if (revokedOffline) RaiseSafe(DevicesChanged);
            return revokedOffline;
        }

        var ok = handler.RevokeDeviceAndDisconnect(deviceId);
        if (ok)
        {
            EmitLog($"Revoked device {deviceId}.");
            RaiseSafe(DevicesChanged);
        }
        return ok;
    }

    public SendMessageOutcome SendChatMessage(string deviceId, string text)
    {
        var handler = _wsHandler;
        if (handler is null)
        {
            return new SendMessageOutcome(false, ProtocolErrorCodes.Unauthorized, "Host is not running.");
        }
        return handler.SendChatMessageToDevice(deviceId, text);
    }

    public bool SendPing(string deviceId) =>
        _wsHandler?.SendPingToDevice(deviceId) ?? false;

    private async Task<bool> HandlePairingApprovalAsync(PendingApprovalRequest req, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingApprovals[req.PairingId] = tcs;

        RaiseSafe(PairingApprovalRequested, req);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
        using var reg = timeoutCts.Token.Register(() => tcs.TrySetResult(false));

        try
        {
            return await tcs.Task;
        }
        finally
        {
            _pendingApprovals.TryRemove(req.PairingId, out _);
        }
    }

    private void RefreshStatusFromLanHost()
    {
        var lanHost = _lanHost;
        if (lanHost is null) return;
        PublishStatus(lanHost.LifecycleState, lanHost.LastError);
    }

    private void PublishStatus(HostLifecycleState state, string? error)
    {
        var certPin = _hostCert is not null ? CertificateManager.ComputeSha256Fingerprint(_hostCert) : string.Empty;
        var devId = _hostIdentity?.DeviceId ?? string.Empty;
        var bound = _lanHost?.CurrentUrls ?? [];
        var isAdv = _lanHost?.IsMdnsAdvertising ?? false;
        var adv = _lanHost?.AdvertisedEndpoints.Select(e => $"wss://{e.Address}:{e.Port}/ws").ToArray() ?? [];

        var snapshot = new HostStatusSnapshot(
            LifecycleState: state,
            HostDeviceId: devId,
            HostName: Environment.MachineName,
            TlsCertSha256: certPin,
            DataDir: _dataDir,
            Port: _port,
            BoundEndpoints: bound,
            IsMdnsAdvertising: isAdv,
            AdvertisedEndpoints: adv,
            LastError: error);

        CurrentStatus = snapshot;
        RaiseSafe(StatusChanged, snapshot);
    }

    private async Task TeardownLockedAsync()
    {
        foreach (var kvp in _pendingApprovals)
        {
            kvp.Value.TrySetResult(false);
        }
        _pendingApprovals.Clear();

        try { _pairingManager?.CancelActiveSession(); } catch { }
        try { _qrImageManager?.Cleanup(); } catch { }

        if (_transferQueueManager is not null)
        {
            List<string> peers;
            lock (_peerTrackingLock)
            {
                peers = _connectedPeerIds.ToList();
                _connectedPeerIds.Clear();
            }
            foreach (var p in peers)
            {
                try { _transferQueueManager.OnPeerDisconnected(p); } catch { }
            }
        }
        if (_wsHandler is not null)
        {
            try { await _wsHandler.NotifyHostStoppingAsync(); } catch { }
        }

        try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
        try { _bleAdvertiser?.Dispose(); } catch { }
        _bleAdvertiser = null;

        try { _hostTelemetryPublisher?.Dispose(); } catch { }
        _hostTelemetryPublisher = null;
        try { _webcamStreamingService?.Dispose(); } catch { }
        _webcamStreamingService = null;
        try { _audioBridgeService?.Dispose(); } catch { }
        _audioBridgeService = null;

        if (_lanHost is not null)
        {
            _lanHost.StateChanged -= RefreshStatusFromLanHost;
            try { await _lanHost.StopAsync(); } catch { }
            try { _lanHost.Dispose(); } catch { }
            _lanHost = null;
        }

        try { _runtimeCts?.Cancel(); } catch { }
        try { _runtimeCts?.Dispose(); } catch { }
        _runtimeCts = null;

        _wsHandler = null;
        _fileTransferEngine = null;
        _transferQueueManager = null;
        _transferCheckpointStore = null;
        _clipboardSyncEngine?.Dispose();
        _clipboardSyncEngine = null;
        _notificationSyncEngine?.Dispose();
        _notificationSyncEngine = null;
        _deviceTelemetryEngine = null;
        _mediaControlsEngine?.Dispose();
        _mediaControlsEngine = null;
        _deviceControlsEngine?.Dispose();
        _deviceControlsEngine = null;
        _findPhoneEngine?.Dispose();
        _findPhoneEngine = null;
        _callsEngine?.Dispose();
        _callsEngine = null;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            _callsAudioCoordinator?.Dispose();
        _callsAudioCoordinator = null;
        _pcRemoteEngine?.Dispose();
        _pcRemoteEngine = null;
        try { _screenMirrorService?.Dispose(); } catch { }
        _screenMirrorService = null;
        try { _pcDisplayCastService?.Dispose(); } catch { }
        _pcDisplayCastService = null;
        _phoneStorageEngine?.Dispose();
        _phoneStorageEngine = null;
        _phoneGalleryEngine?.Dispose();
        _phoneGalleryEngine = null;
        lock (_storageLock)
        {
            foreach (var entry in _storageGrants.Values) entry.Grant.Revoke();
            _storageGrants.Clear();
        }
        _pcStorageEngine?.Dispose();
        _pcStorageEngine = null;
        _pairingManager = null;
        try { _qrImageManager?.Dispose(); } catch { }
        _qrImageManager = null;
        _deviceStore = null;
        try { _hostIdentity?.Dispose(); } catch { }
        _hostIdentity = null;
        try { _hostCert?.Dispose(); } catch { }
        _hostCert = null;

        try { _ownershipGuard?.Dispose(); } catch { }
        _ownershipGuard = null;
    }

    public IReadOnlyList<FileTransferSnapshot> GetFileTransfers() =>
        _fileTransferEngine?.GetSnapshots() ?? [];

    public (bool Accepted, string? TransferId, string? ErrorMessage) OfferFile(string deviceId, string localFilePath) =>
        _fileTransferEngine?.OfferOutgoingFile(deviceId, localFilePath) ?? (false, null, "Host runtime is not running.");

    public bool AcceptFileTransfer(string transferId, string? destinationDirectory = null) =>
        _fileTransferEngine?.AcceptIncomingOffer(transferId, destinationDirectory) ?? false;

    public bool RejectFileTransfer(string transferId, string? reason = null) =>
        _fileTransferEngine?.RejectIncomingOffer(transferId, reason) ?? false;

    public void CancelFileTransfer(string transferId, string? reason = null)
    {
        if (_transferQueueManager is not null) _transferQueueManager.CancelItem(transferId);
        else _fileTransferEngine?.CancelTransfer(transferId, reason);
    }

    public (int QueuedCount, IReadOnlyList<string> Errors) EnqueueFiles(string deviceId, IReadOnlyList<string> filePaths) =>
        _transferQueueManager?.EnqueueOutgoingFiles(deviceId, filePaths) ?? (0, ["Host runtime is not running."]);

    public (int QueuedCount, IReadOnlyList<string> Errors) EnqueueFolder(string deviceId, string folderPath, FileCollisionPolicy collisionPolicy = FileCollisionPolicy.Rename) =>
        _transferQueueManager?.EnqueueOutgoingFolder(deviceId, folderPath, collisionPolicy) ?? (0, ["Host runtime is not running."]);

    public IReadOnlyList<QueuedTransferView> GetTransferQueue() =>
        _transferQueueManager?.GetQueueItems() ?? [];

    public TransferBatchSummary GetTransferBatchSummary() =>
        _transferQueueManager?.GetBatchSummary() ?? new(0, 0, 0, 0, 0, 0, 0, null, null);

    public bool RemoveQueuedTransfer(string queueId) =>
        _transferQueueManager?.RemoveQueuedItem(queueId) ?? false;

    public void CancelAllTransfers() =>
        _transferQueueManager?.CancelAll();

    public void ClearFinishedTransfers() =>
        _transferQueueManager?.ClearFinished();

    public bool RetryTransfer(string idOrTransferId) =>
        _transferQueueManager?.RetryItem(idOrTransferId) ?? false;

    public bool PauseTransfer(string idOrTransferId) =>
        _transferQueueManager?.PauseItem(idOrTransferId) ?? false;

    public bool ResumeTransfer(string idOrTransferId) =>
        _transferQueueManager?.ResumeItem(idOrTransferId) ?? false;

    public void AcceptIncomingBatch(string batchId, string? destinationDirectory = null) =>
        _transferQueueManager?.AcceptIncomingBatch(batchId, destinationDirectory);

    public void RejectIncomingBatch(string batchId) =>
        _transferQueueManager?.RejectIncomingBatch(batchId);

    public void SetAutoAcceptForDevice(string deviceId, bool enabled) =>
        _transferQueueManager?.SetAutoAcceptForDevice(deviceId, enabled);

    public bool IsAutoAcceptEnabledForDevice(string deviceId) =>
        _transferQueueManager?.IsAutoAcceptEnabledForDevice(deviceId) ?? false;

    public IReadOnlyList<TransferHistoryEntry> GetTransferHistory() =>
        (_transferQueueManager?.GetHistory() ?? new TransferHistoryStore(_dataDir).GetEntries());

    public void ClearTransferHistory()
    {
        if (_transferQueueManager is not null) _transferQueueManager.ClearHistory();
        else new TransferHistoryStore(_dataDir).Clear();
    }

    public void RecordLocalClipboardChange() => _clipboardSyncEngine?.RecordLocalChange();

    public ClipboardSyncSnapshot GetClipboardStatus() =>
        _clipboardSyncEngine?.CurrentSnapshot ?? new(null, 0, null, null, null);

    public (bool Sent, string? StatusMessage) PublishClipboard(
        string deviceId,
        string? text,
        bool isSensitive = false,
        bool requireAutoSyncEnabled = false,
        string? htmlText = null)
    {
        var result = _clipboardSyncEngine?.PublishLocalClipboard(deviceId, text, isSensitive, requireAutoSyncEnabled, htmlText)
            ?? (false, "Host runtime is not running.");
        if (result.Sent && !string.IsNullOrEmpty(text))
        {
            _clipboardHistoryStore?.AddIfEnabled(text, "Sent", deviceId, isSensitive, htmlText);
        }
        return result;
    }

    public bool IsClipboardPaused => _clipboardSyncEngine?.IsPaused ?? false;
    public void SetClipboardPaused(bool paused) => _clipboardSyncEngine?.SetPaused(paused);
    public bool IsClipboardHistoryEnabled => _clipboardHistoryStore?.IsEnabled ?? false;
    public void SetClipboardHistoryEnabled(bool enabled) => _clipboardHistoryStore?.SetEnabled(enabled);
    public IReadOnlyList<ClipboardHistoryEntry> GetClipboardHistory() => _clipboardHistoryStore?.GetEntries() ?? [];
    public bool DeleteClipboardHistoryEntry(string id) => _clipboardHistoryStore?.Delete(id) ?? false;
    public void ClearClipboardHistory() => _clipboardHistoryStore?.Clear();

    public bool TryClaimClipboardImageSend(string deviceId, string? sha256Hex, bool requireAutoSyncEnabled) =>
        _clipboardSyncEngine?.TryClaimImageSend(deviceId, sha256Hex, requireAutoSyncEnabled) ?? false;

    public bool EnqueueClipboardImage(string deviceId, string imagePath) =>
        _transferQueueManager?.EnqueueClipboardImage(deviceId, imagePath) ?? false;

    public void SetClipboardSyncForDevice(string deviceId, bool enabled) =>
        _clipboardSyncEngine?.SetClipboardSyncEnabledForDevice(deviceId, enabled);

    public void SetClipboardAutoSendForDevice(string deviceId, bool enabled) =>
        _clipboardSyncEngine?.SetAutoSendForDevice(deviceId, enabled);

    public void SetClipboardAutoReceiveForDevice(string deviceId, bool enabled) =>
        _clipboardSyncEngine?.SetAutoReceiveForDevice(deviceId, enabled);

    public bool IsClipboardSyncEnabledForDevice(string deviceId) =>
        _clipboardSyncEngine?.IsClipboardSyncEnabledForDevice(deviceId) ?? false;

    public bool IsClipboardAutoSendEnabledForDevice(string deviceId) =>
        _clipboardSyncEngine?.IsAutoSendEnabledForDevice(deviceId) ?? false;

    public bool IsClipboardAutoReceiveEnabledForDevice(string deviceId) =>
        _clipboardSyncEngine?.IsAutoReceiveEnabledForDevice(deviceId) ?? false;

    public (bool Copied, string StatusMessage) CopyPendingReceivedClipboard() =>
        _clipboardSyncEngine?.CopyPendingReceivedText() ?? (false, "Host runtime is not running.");

    public NotificationFeedSnapshot GetNotificationFeed() =>
        _notificationSyncEngine?.CurrentSnapshot ?? new([], new Dictionary<string, NotificationDeviceStatus>(), false, null);

    public void SetNotificationMirrorForDevice(string deviceId, bool enabled) =>
        _notificationSyncEngine?.SetNotificationMirrorEnabledForDevice(deviceId, enabled);

    public bool IsNotificationMirrorEnabledForDevice(string deviceId) =>
        _notificationSyncEngine?.IsNotificationMirrorEnabledForDevice(deviceId) ?? false;

    public bool IsNotificationsPaused => _notificationSyncEngine?.IsWindowsPaused ?? false;

    public void SetNotificationsPaused(bool paused) =>
        _notificationSyncEngine?.SetWindowsPaused(paused);

    public bool RequestNotificationSnapshot(string deviceId) =>
        _notificationSyncEngine?.RequestSnapshot(deviceId) ?? false;

    public bool RequestNotificationEnable(string deviceId) =>
        _notificationSyncEngine?.RequestEnable(deviceId) ?? false;

    public (bool Sent, string? ErrorMessage) DismissNotification(string notificationId) =>
        _notificationSyncEngine?.DismissNotification(notificationId) ?? (false, "Host runtime is not running.");

    public (bool Sent, string? ErrorMessage) MarkNotificationAsRead(string notificationId) =>
        _notificationSyncEngine?.MarkNotificationAsRead(notificationId) ?? (false, "Host runtime is not running.");

    public (bool Sent, string? ErrorMessage) ReplyToNotification(string notificationId, string replyText) =>
        _notificationSyncEngine?.ReplyToNotification(notificationId, replyText) ?? (false, "Host runtime is not running.");

    public (int QueuedCount, int ChunkCount, string? ErrorMessage) DismissAllNotifications(string deviceId) =>
        _notificationSyncEngine?.DismissAll(deviceId) ?? (0, 0, "Host runtime is not running.");

    public void ClearNotificationFeed(string? deviceId = null) =>
        _notificationSyncEngine?.ClearFeed(deviceId);

    public IReadOnlyDictionary<string, DeviceTelemetryState> GetDeviceTelemetrySnapshots() =>
        _deviceTelemetryEngine?.GetSnapshots() ?? new Dictionary<string, DeviceTelemetryState>();

    public DeviceTelemetryState? GetDeviceTelemetrySnapshot(string? deviceId) =>
        _deviceTelemetryEngine?.GetSnapshot(deviceId);

    public bool IsDeviceTelemetryEnabledForDevice(string deviceId) =>
        _deviceTelemetryEngine?.IsDeviceTelemetryEnabledForDevice(deviceId) ?? true;

    public void SetDeviceTelemetryEnabledForDevice(string deviceId, bool enabled) =>
        _deviceTelemetryEngine?.SetDeviceTelemetryEnabledForDevice(deviceId, enabled);

    public (bool Sent, string? Message) RequestDeviceTelemetryRefresh(string deviceId) =>
        _deviceTelemetryEngine?.RequestRefresh(deviceId) ?? (false, "Host runtime is not running.");

    public IReadOnlyDictionary<string, DeviceMediaState> GetMediaStates() =>
        _mediaControlsEngine?.GetSnapshots() ?? new Dictionary<string, DeviceMediaState>();

    public DeviceMediaState? GetMediaState(string? deviceId) =>
        _mediaControlsEngine?.GetSnapshot(deviceId);

    public bool IsMediaControlsEnabledForDevice(string deviceId) =>
        _mediaControlsEngine?.IsMediaControlsEnabledForDevice(deviceId) ?? false;

    public void SetMediaControlsEnabledForDevice(string deviceId, bool enabled) =>
        _mediaControlsEngine?.SetMediaControlsEnabledForDevice(deviceId, enabled);

    public bool IsMediaDisplayPausedLocally =>
        _mediaControlsEngine?.IsWindowsLocalDisplayPaused ?? false;

    public void SetMediaDisplayPausedLocally(bool paused) =>
        _mediaControlsEngine?.SetWindowsLocalDisplayPaused(paused);

    public bool HideMediaMetadata =>
        _mediaControlsEngine?.HideMediaMetadata ?? false;

    public void SetHideMediaMetadata(bool hide) =>
        _mediaControlsEngine?.SetHideMediaMetadata(hide);

    public bool SelectMediaSession(string deviceId, string? sessionKey) =>
        _mediaControlsEngine?.SelectLocalSession(deviceId, sessionKey) ?? false;

    public (bool Sent, string? ErrorMessage) SendMediaCommand(
        string deviceId,
        string sessionKey,
        string command,
        long? positionMs = null,
        long? deltaMs = null) =>
        _mediaControlsEngine?.SendCommand(deviceId, sessionKey, command, positionMs, deltaMs)
        ?? (false, "Host runtime is not running.");

    public (bool Sent, string? Message) RequestMediaRefresh(string deviceId) =>
        _mediaControlsEngine?.RequestRefresh(deviceId) ?? (false, "Host runtime is not running.");

    public IReadOnlyDictionary<string, DeviceControlsSnapshot> GetDeviceControlSnapshots() =>
        _deviceControlsEngine?.GetSnapshots() ?? new Dictionary<string, DeviceControlsSnapshot>();

    public DeviceControlsSnapshot? GetDeviceControlSnapshot(string? deviceId) =>
        _deviceControlsEngine?.GetSnapshot(deviceId);

    public bool IsDeviceControlsEnabledForDevice(string deviceId) =>
        _deviceControlsEngine?.IsDeviceControlsEnabledForDevice(deviceId) ?? false;

    public void SetDeviceControlsEnabledForDevice(string deviceId, bool enabled) =>
        _deviceControlsEngine?.SetDeviceControlsEnabledForDevice(deviceId, enabled);

    public (bool Sent, string? ErrorMessage) SendDeviceControlCommand(
        string deviceId,
        string target,
        string action,
        int? intValue = null,
        bool? boolValue = null,
        string? modeValue = null) =>
        _deviceControlsEngine?.SendCommand(deviceId, target, action, intValue, boolValue, modeValue)
        ?? (false, "Host runtime is not running.");

    public (bool Sent, string? Message) RequestDeviceControlsRefresh(string deviceId) =>
        _deviceControlsEngine?.RequestRefresh(deviceId) ?? (false, "Host runtime is not running.");

    public DeviceFindPhoneState GetFindPhoneSnapshot(string? deviceId) =>
        _findPhoneEngine?.GetSnapshot(deviceId)
        ?? new DeviceFindPhoneState(deviceId ?? string.Empty, false, false, false, 0, false, "Host runtime is not running.");

    public (bool Sent, string Message) TriggerFindPhoneRing(string deviceId, int durationSeconds = 60, bool flashTorch = false) =>
        _findPhoneEngine?.RingOrStop(deviceId, startRinging: true, durationSeconds, flashTorch)
        ?? (false, "Host runtime is not running.");

    public (bool Sent, string Message) StopFindPhoneRing(string deviceId) =>
        _findPhoneEngine?.RingOrStop(deviceId, startRinging: false)
        ?? (false, "Host runtime is not running.");

    public Calls.DeviceCallsSnapshot GetCallsSnapshot(string? deviceId) =>
        _callsEngine?.GetSnapshot(deviceId)
        ?? new Calls.DeviceCallsSnapshot(deviceId ?? string.Empty, false, false, false, null, [], [], null, false, "Host runtime is not running.", false);

    public bool IsCallsEnabledForDevice(string deviceId) =>
        _callsEngine?.IsEnabledForDevice(deviceId) ?? false;

    public void SetCallsEnabledForDevice(string deviceId, bool enabled) =>
        _callsEngine?.SetEnabledForDevice(deviceId, enabled);

    public (bool Sent, string? ErrorMessage) DialPhoneNumber(string deviceId, string phoneNumber, string? provider = null, string? simId = null) =>
        _callsEngine?.SendDial(deviceId, phoneNumber, provider, simId) ?? (false, "Host runtime is not running.");

    public (bool Sent, string? ErrorMessage) OpenSmsForNumber(string deviceId, string phoneNumber, string? provider = null) =>
        _callsEngine?.SendText(deviceId, phoneNumber, provider) ?? (false, "Host runtime is not running.");

    public Task<(bool Sent, string? ErrorMessage)> AnswerPhoneCallAsync(string deviceId) =>
        _callsEngine?.SendAnswerAsync(deviceId) ??
        Task.FromResult<(bool, string?)>((false, "Host runtime is not running."));

    public (bool Sent, string? ErrorMessage) EndPhoneCall(string deviceId) =>
        _callsEngine?.SendEnd(deviceId) ?? (false, "Host runtime is not running.");

    public Calls.CallsAudioState? GetCallsAudioState() =>
        _callsEngine?.CurrentAudioState;

    public void RequestCallAudio(string deviceId, Calls.CallAudioTarget target)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) &&
            _callsEngine?.IsEnabledForDevice(deviceId) == true)
            _callsAudioCoordinator?.RequestAudio(deviceId, target);
    }

    public (bool Success, string? ErrorMessage) SetCallMicrophoneMuted(bool muted) =>
        _callsEngine?.SetMicrophoneMuted(muted) ?? (false, "Host runtime is not running.");

    public void SetPreferredCallAudioDevices(string? speakerId, string? micId) =>
        _callsEngine?.SetPreferredAudioDevices(speakerId, micId);

    public (bool Sent, string? Message) RequestCallsRefresh(string deviceId) =>
        _callsEngine?.RequestRefresh(deviceId) ?? (false, "Host runtime is not running.");

    public PcRemoteDeviceSnapshot GetPcRemoteSnapshot(string? deviceId) =>
        _pcRemoteEngine?.GetSnapshot(deviceId)
        ?? new PcRemoteDeviceSnapshot(deviceId ?? string.Empty, false, false, 0, false, "Host runtime is not running.");

    public bool IsPcRemoteEnabledForDevice(string deviceId) =>
        _pcRemoteEngine?.IsEnabledForDevice(deviceId) ?? false;

    public void SetPcRemoteEnabledForDevice(string deviceId, bool enabled) =>
        _pcRemoteEngine?.SetEnabledForDevice(deviceId, enabled);

    public void SetPcRemotePowerActionsEnabledForDevice(string deviceId, bool enabled) =>
        _pcRemoteEngine?.SetPowerActionsEnabledForDevice(deviceId, enabled);

    public void StopPcRing() =>
        _pcRemoteEngine?.StopRingingFromPc();

    public void DismissFindPcAlert() =>
        _pcRemoteEngine?.DismissFindAlertFromPc();

    public ScreenMirrorStatusSnapshot GetScreenMirrorStatus() =>
        _screenMirrorService?.CurrentSnapshot
        ?? new ScreenMirrorStatusSnapshot(ScreenMirrorState.Standby, null, null, 0, 0, 0, 0, "Host runtime is not running.");

    public bool RequestStartScreenMirror(string deviceId, int maxLongEdge = 1280, int targetFps = 30, int bitrateBps = 4_000_000) =>
        _screenMirrorService?.RequestStartFromWindows(deviceId, maxLongEdge, targetFps, bitrateBps) ?? false;

    public void StopScreenMirrorSession(string reason = "Stopped on Windows.") =>
        _screenMirrorService?.StopSession(reason);

    public void SetScreenMirrorAudioMuted(bool muted) =>
        _screenMirrorService?.SetAudioMuted(muted);

    public bool StartMirrorControl(string mirrorId) =>
        GetScreenMirrorStatus() is { State: ScreenMirrorState.Streaming, DeviceId: { } device, SessionId: var id } &&
        id == mirrorId && _crossControlService?.StartMirrorControl(device, mirrorId) == true;

    public void StopMirrorControl(string mirrorId) => _crossControlService?.StopMirrorControl(mirrorId);

    public bool SendMirrorInput(string mirrorId, MirrorInput input) =>
        GetScreenMirrorStatus() is { State: ScreenMirrorState.Streaming, DeviceId: { } device, SessionId: var id } &&
        id == mirrorId && _crossControlService?.SendMirrorInput(device, mirrorId, input) == true;

    public PcDisplayStatusSnapshot GetPcDisplayStatus() =>
        _pcDisplayCastService?.CurrentSnapshot
        ?? new PcDisplayStatusSnapshot(false, null, null, 0, 0, 0, false, [], "Host runtime is not running.");

    public (bool Started, string Message) StartPcDisplayCast(string deviceId, string? displayId = null) =>
        _pcDisplayCastService?.StartSessionForDevice(deviceId, displayId)
        ?? (false, "Host runtime is not running.");

    public void StopPcDisplayCast(string reason = "Stopped on Windows.") =>
        _pcDisplayCastService?.StopSession(reason);

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        var ble = _bleAdvertiser;
        if (ble is null || _disposed) return;

        if (e.Mode == PowerModes.Suspend)
        {
            try { ble.Stop(); } catch { }
        }
        else if (e.Mode == PowerModes.Resume && _lanHost is not null)
        {
            try { ble.Start(); } catch { }
        }
    }

    private readonly object _logFileLock = new();

    private void EmitLog(string message)
    {
        RaiseSafe(LogEmitted, message);
        if (_disposed) return;

        var line = $"[{DateTimeOffset.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}";
        if (Interlocked.CompareExchange(ref _logWriterStarted, 1, 0) == 0)
        {
            _logWriterTask = Task.Run(DrainLogChannelAsync);
        }
        _logChannel.Writer.TryWrite(line);
    }

    private async Task DrainLogChannelAsync()
    {
        const long MaxLogBytes = 256 * 1024;
        var logPath = Path.Combine(_dataDir, "host-runtime.log");
        var rotatedPath = Path.Combine(_dataDir, "host-runtime.log.1");
        try
        {
            await foreach (var firstLine in _logChannel.Reader.ReadAllAsync())
            {
                try
                {
                    Directory.CreateDirectory(_dataDir);
                    if (File.Exists(logPath) && new FileInfo(logPath).Length > MaxLogBytes)
                    {
                        File.Move(logPath, rotatedPath, overwrite: true);
                    }
                    await using var fs = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.Read);
                    await using var writer = new StreamWriter(fs);
                    await writer.WriteAsync(firstLine);
                    while (_logChannel.Reader.TryRead(out var next))
                    {
                        await writer.WriteAsync(next);
                    }
                    await writer.FlushAsync();
                }
                catch
                {
                    // Ignore file-logging I/O errors so runtime never crashes.
                }
            }
        }
        catch
        {
            // Ignore channel teardown exceptions.
        }
    }

    private static void RaiseSafe(Action? handler)
    {
        if (handler is null) return;
        try { handler(); } catch { }
    }

    private static void RaiseSafe<T>(Action<T>? handler, T arg)
    {
        if (handler is null) return;
        try { handler(arg); } catch { }
    }

    private static void RaiseSafe<T1, T2>(Action<T1, T2>? handler, T1 a1, T2 a2)
    {
        if (handler is null) return;
        try { handler(a1, a2); } catch { }
    }

    private static void RaiseSafe<T1, T2, T3>(Action<T1, T2, T3>? handler, T1 a1, T2 a2, T3 a3)
    {
        if (handler is null) return;
        try { handler(a1, a2, a3); } catch { }
    }

    public WebcamStatusSnapshot GetWebcamStatus() =>
        _webcamStreamingService?.CurrentSnapshot ?? new WebcamStatusSnapshot(
            WebcamSessionState.Standby, null, null, null, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null);

    public WebcamRemoteState GetWebcamRemoteState() =>
        _webcamStreamingService?.CurrentRemoteState ?? new WebcamRemoteState();

    public void StopWebcamSession(string reason = "Stopped on Windows.") =>
        _webcamStreamingService?.StopSession(reason);

    public void SetWebcamPreviewEnabled(bool enabled) =>
        _webcamStreamingService?.SetPreviewEnabled(enabled);

    public CrossControlDiagnosticsSnapshot GetCrossControlDiagnostics(string deviceId) =>
        _wsHandler?.GetCrossControlDiagnostics(deviceId) ?? new();

    public CrossControlRuntimeState GetCrossControlState() =>
        _crossControlService?.GetState() ?? new();

    public void UpdateCrossControlConfig(CrossControlConfig config) =>
        _crossControlService?.UpdateConfig(config);

    public void StopCrossControl(string reason = "emergency_stop") =>
        _crossControlService?.EmergencyStop(reason);

    public bool SendWebcamStartRequest(string deviceId, string preset = "balanced", string facing = "back") =>
        _webcamStreamingService?.SendStartRequest(deviceId, preset, facing) ?? false;

    public bool SendWebcamRemoteCommand(string command, string? value = null) =>
        _webcamStreamingService?.SendRemoteCommand(command, value) ?? false;

    public void SetWebcamOrientationOptions(bool autoOrientation, int manualRotationOffset, bool outputMirror)
    {
        if (_webcamStreamingService is not null)
        {
            _webcamStreamingService.AutoOrientation = autoOrientation;
            _webcamStreamingService.ManualRotationOffset = manualRotationOffset;
            _webcamStreamingService.OutputMirrorEnabled = outputMirror;
        }
    }

    public void SetWebcamFillFrameMode(bool fillFrame)
    {
        if (_webcamStreamingService is not null)
        {
            _webcamStreamingService.FillFrameMode = fillFrame;
        }
    }

    public AudioBridgeStatusSnapshot GetAudioBridgeStatus() =>
        _audioBridgeService?.GetStatusSnapshot() ?? new AudioBridgeStatusSnapshot(false, null, null, false, null);

    public bool StartAudioBridgeSession(string deviceId, string mode, out string? error)
    {
        error = null;
        if (_audioBridgeService is null)
        {
            error = "Audio service is not running.";
            return false;
        }
        return _audioBridgeService.StartSession(deviceId, mode, out error);
    }

    public void StopAudioBridgeSession(string reason = "Stopped on Windows.") =>
        _audioBridgeService?.StopSession(sendStopToPeer: true, reason: reason);

    public PhoneStorageDeviceSnapshot GetPhoneStorageSnapshot(string? deviceId) =>
        _phoneStorageEngine?.GetSnapshot(deviceId)
        ?? new PhoneStorageDeviceSnapshot(deviceId ?? string.Empty, false, false, null, "Host runtime is not running.", string.Empty, null, [], false, null);

    public bool RequestPhoneStorageAccessStatus(string deviceId) =>
        _phoneStorageEngine?.RequestAccessStatus(deviceId) ?? false;

    public bool ListPhoneStorageDirectory(string deviceId, string path, bool forceRefresh = false) =>
        _phoneStorageEngine?.ListDirectory(deviceId, path, forceRefresh) ?? false;

    public (bool Sent, string? ErrorMessage) DownloadFromPhoneStorage(
        string deviceId,
        IReadOnlyList<string> paths,
        string destinationDirectory,
        bool isClipboardCopy = false) =>
        _phoneStorageEngine?.RequestDownload(deviceId, paths, destinationDirectory, isClipboardCopy)
        ?? (false, "Host runtime is not running.");

    public PhoneGalleryDeviceSnapshot GetPhoneGallerySnapshot(string? deviceId) =>
        _phoneGalleryEngine?.GetSnapshot(deviceId)
        ?? new PhoneGalleryDeviceSnapshot(
            deviceId ?? string.Empty, false, false, "none", "Host runtime is not running.",
            "all", null, string.Empty, "date_desc", [], [], false, false, null);

    public bool RequestPhoneGalleryAccessStatus(string deviceId) =>
        _phoneGalleryEngine?.RequestAccessStatus(deviceId) ?? false;

    public bool RequestPhoneGalleryAlbums(string deviceId) =>
        _phoneGalleryEngine?.RequestAlbums(deviceId) ?? false;

    public bool ListPhoneGalleryMedia(
        string deviceId,
        string collection,
        string? albumId = null,
        string? searchQuery = null,
        string sortOrder = "date_desc",
        bool append = false) =>
        _phoneGalleryEngine?.ListMedia(deviceId, collection, albumId, searchQuery, sortOrder, append) ?? false;

    public bool LoadNextPhoneGalleryPage(string deviceId) =>
        _phoneGalleryEngine?.LoadNextPage(deviceId) ?? false;

    public bool RequestPhoneGalleryThumbnail(string deviceId, string itemId, string mediaType) =>
        _phoneGalleryEngine?.RequestThumbnail(deviceId, itemId, mediaType) ?? false;

    public byte[]? GetPhoneGalleryThumbnail(string deviceId, string itemId) =>
        _phoneGalleryEngine?.GetThumbnailBytes(deviceId, itemId);

    public (bool Sent, string? ErrorMessage) DownloadPhoneGalleryMedia(
        string deviceId,
        IReadOnlyList<string> itemIds,
        string destinationDirectory) =>
        _phoneGalleryEngine?.RequestDownload(deviceId, itemIds, destinationDirectory)
        ?? (false, "Host runtime is not running.");

    public (bool Sent, string? ErrorMessage) PreviewPhoneGalleryMedia(string deviceId, string itemId, int size = 1600) =>
        _phoneGalleryEngine?.RequestPreview(deviceId, itemId, size)
        ?? (false, "Host runtime is not running.");

    public (bool Sent, string? ErrorMessage) SharePhoneGalleryMedia(
        string deviceId,
        IReadOnlyList<string> itemIds) =>
        _phoneGalleryEngine?.RequestShare(deviceId, itemIds)
        ?? (false, "Host runtime is not running.");

    public void CancelGalleryImage(string deviceId, string? thumbnailId = null) =>
        _phoneGalleryEngine?.CancelImage(deviceId, thumbnailId);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _crossControlService?.Dispose();
        await StopAsync();
        _logChannel.Writer.TryComplete();
        if (_logWriterTask is not null)
        {
            try { await _logWriterTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
        _lifecycleGate.Dispose();
    }
}
