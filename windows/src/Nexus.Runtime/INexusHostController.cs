using Nexus.Core.Protocol;
using Nexus.Runtime.CrossControl;
using Nexus.Runtime.FindPhone;
using Nexus.Host.Clipboard;
using Nexus.Host.Notifications;
using Nexus.Host.Pairing;
using Nexus.Host.Storage;
using Nexus.Host.Telemetry;
using Nexus.Host.Transfers;
using Nexus.Runtime.Audio;
using Nexus.Runtime.Controls;
using Nexus.Runtime.Media;
using Nexus.Runtime.PcDisplay;
using Nexus.Runtime.PhoneStorage;
using Nexus.Runtime.Remote;
using Nexus.Runtime.ScreenMirror;
using Nexus.Runtime.Webcam;

namespace Nexus.Runtime;

public enum HostLifecycleState
{
    Stopped,
    Starting,
    Running,
    PausedNoLan,
    BindFailed
}

public sealed record HostStatusSnapshot(
    HostLifecycleState LifecycleState,
    string HostDeviceId,
    string HostName,
    string TlsCertSha256,
    string DataDir,
    int Port,
    IReadOnlyList<string> BoundEndpoints,
    bool IsMdnsAdvertising,
    IReadOnlyList<string> AdvertisedEndpoints,
    string? LastError);

public sealed record CrossControlDiagnosticsSnapshot(
    long GeneratedCount = 0,
    long SentCount = 0,
    long TransportFailures = 0,
    string LastTransportError = "none",
    long AckReceivedCount = 0,
    bool PhoneServiceAvailable = false,
    bool PhoneArmed = false,
    bool PhoneCursorOverlay = false,
    long PhoneReceivedCount = 0,
    long PhoneAcceptedCount = 0,
    long PhoneRejectedCount = 0,
    string PhoneLastRejection = "none",
    string PhoneLastGestureResult = "none");

public sealed record AuthenticatedSessionInfo(
    string SessionId,
    string DeviceId,
    string DeviceName,
    string DeviceKind,
    DateTimeOffset ConnectedAtUtc,
    IReadOnlyList<string>? Capabilities = null);

public sealed record SendMessageOutcome(
    bool Queued,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record DisconnectDeviceOutcome(
    bool Disconnected,
    bool RemoteAcknowledged,
    string Message);

public sealed record PairingLifecycleEvent(
    string PairingId,
    string Status, // "Created", "Approved", "Rejected", "Completed", "Cancelled", "Expired"
    string? DeviceId = null,
    string? DeviceName = null,
    string? ErrorMessage = null);

/// <summary>
/// UI-independent abstraction for controlling the Nexus host runtime.
/// Suitable for in-process desktop hosting (Phase 4A) or future local IPC background agents.
/// </summary>
public interface INexusHostController : IAsyncDisposable
{
    HostStatusSnapshot CurrentStatus { get; }

    event Action<HostStatusSnapshot>? StatusChanged;
    event Action? DevicesChanged;
    event Action<PendingApprovalRequest>? PairingApprovalRequested;
    event Action<PairingLifecycleEvent>? PairingStateChanged;
    event Action<string, string, string>? ChatMessageReceived; // deviceId, senderName, text
    event Action<string, long>? PongReceived; // deviceId, rttMs
    event Action<string>? LogEmitted;
    event Action<FileTransferSnapshot>? FileTransferUpdated;
    event Action? TransferQueueChanged;
    event Action<ClipboardSyncSnapshot>? ClipboardUpdated;
    event Func<string, uint?, string?, bool>? ApplyLocalClipboardRequested;
    void RecordLocalClipboardChange() { }
    event Action<NotificationFeedSnapshot>? NotificationsUpdated;
    event Action<NotificationAlertEvent>? NotificationAlertRequested;
    event Action? DeviceTelemetryChanged;
    event Action? MediaStateChanged;
    event Action? DeviceControlsChanged;
    event Action? FindPhoneStateChanged { add { } remove { } }
    event Action? CallsChanged { add { } remove { } }
    event Action? PcRemoteChanged { add { } remove { } }
    event Action<string>? PcFindRequested { add { } remove { } }
    event Action<ScreenMirrorStatusSnapshot>? ScreenMirrorStatusChanged { add { } remove { } }
    event Action<byte[], int, int, ulong>? ScreenMirrorPreviewFrameReady { add { } remove { } }
    event Action? ScreenMirrorPreviewCleared { add { } remove { } }
    event Action<PcDisplayStatusSnapshot>? PcDisplayStatusChanged { add { } remove { } }
    event Action<WebcamStatusSnapshot>? WebcamStatusChanged;
    event Action<byte[], int, int, ulong>? WebcamPreviewFrameReady;
    event Action? WebcamPreviewCleared;
    event Action<WebcamRemoteState>? WebcamRemoteStateChanged;
    event Action<WebcamCommandAck>? WebcamCommandAckReceived;
    event Action<string>? WebcamPhoneSessionStarted;
    event Action<AudioBridgeStatusSnapshot>? AudioBridgeStatusChanged { add { } remove { } }
    event Action<string>? PhoneStorageStateChanged { add { } remove { } }
    event Action<ClipboardCopyReadyEvent>? PhoneStorageClipboardCopyReady { add { } remove { } }
    Stream? OpenGalleryVideo(string device, string item) => null;
    event Action<(string Device, string Item)>? GalleryThumbnailChanged { add { } remove { } }
    event Action<string>? PhoneGalleryStateChanged { add { } remove { } }
    event Action<PhoneGalleryPreviewReadyEvent>? PhoneGalleryPreviewReady { add { } remove { } }
    event Action<PhoneGalleryShareReadyEvent>? PhoneGalleryShareReady { add { } remove { } }

    Task<bool> StartAsync(int port = 5443, CancellationToken ct = default);
    Task StopAsync();

    QrPairingPayload? CreatePairingSession(out string? errorMessage);
    bool CancelPairing();
    bool ApprovePairing(string pairingId);
    bool RejectPairing(string pairingId);

    IReadOnlyList<TrustedDeviceRecord> ListTrustedDevices();
    IReadOnlyList<AuthenticatedSessionInfo> GetAuthenticatedSessions();
    Task<DisconnectDeviceOutcome> DisconnectDeviceAsync(string deviceId, CancellationToken ct = default);
    PcStorage.StorageAccess GetStorageAccess(string id) => PcStorage.StorageAccess.Off;
    void SetStorageAccess(string id, PcStorage.StorageAccess access) => throw new NotSupportedException();
    bool RevokeDevice(string deviceId);

    SendMessageOutcome SendChatMessage(string deviceId, string text);
    bool SendPing(string deviceId);

    IReadOnlyList<FileTransferSnapshot> GetFileTransfers() => [];
    (bool Accepted, string? TransferId, string? ErrorMessage) OfferFile(string deviceId, string localFilePath) => (false, null, "Not supported.");
    bool AcceptFileTransfer(string transferId, string? destinationDirectory = null) => false;
    bool RejectFileTransfer(string transferId, string? reason = null) => false;
    void CancelFileTransfer(string transferId, string? reason = null) { }

    (int QueuedCount, IReadOnlyList<string> Errors) EnqueueFiles(string deviceId, IReadOnlyList<string> filePaths) => (0, []);
    (int QueuedCount, IReadOnlyList<string> Errors) EnqueueFolder(string deviceId, string folderPath, FileCollisionPolicy collisionPolicy = FileCollisionPolicy.Rename) => (0, []);
    IReadOnlyList<QueuedTransferView> GetTransferQueue() => [];
    TransferBatchSummary GetTransferBatchSummary() => new(0, 0, 0, 0, 0, 0, 0, null, null);
    bool RemoveQueuedTransfer(string queueId) => false;
    void CancelAllTransfers() { }
    void ClearFinishedTransfers() { }
    bool RetryTransfer(string idOrTransferId) => false;
    bool PauseTransfer(string idOrTransferId) => false;
    bool ResumeTransfer(string idOrTransferId) => false;
    void AcceptIncomingBatch(string batchId, string? destinationDirectory = null) { }
    void RejectIncomingBatch(string batchId) { }
    void SetAutoAcceptForDevice(string deviceId, bool enabled) { }
    bool IsAutoAcceptEnabledForDevice(string deviceId) => false;
    IReadOnlyList<TransferHistoryEntry> GetTransferHistory() => [];
    void ClearTransferHistory() { }

    ClipboardSyncSnapshot GetClipboardStatus() => new(null, 0, null, null, null);
    (bool Sent, string? StatusMessage) PublishClipboard(string deviceId, string? text, bool isSensitive = false, bool requireAutoSyncEnabled = false, string? htmlText = null) => (false, "Not supported.");
    bool TryClaimClipboardImageSend(string deviceId, string? sha256Hex, bool requireAutoSyncEnabled) => false;
    bool EnqueueClipboardImage(string deviceId, string imagePath) => false;
    void SetClipboardSyncForDevice(string deviceId, bool enabled) { }
    void SetClipboardAutoSendForDevice(string deviceId, bool enabled) { }
    void SetClipboardAutoReceiveForDevice(string deviceId, bool enabled) { }
    bool IsClipboardSyncEnabledForDevice(string deviceId) => false;
    bool IsClipboardAutoSendEnabledForDevice(string deviceId) => false;
    bool IsClipboardAutoReceiveEnabledForDevice(string deviceId) => false;
    (bool Copied, string StatusMessage) CopyPendingReceivedClipboard() => (false, "Not supported.");
    bool IsClipboardPaused => false;
    void SetClipboardPaused(bool paused) { }
    bool IsClipboardHistoryEnabled => false;
    void SetClipboardHistoryEnabled(bool enabled) { }
    IReadOnlyList<ClipboardHistoryEntry> GetClipboardHistory() => [];
    bool DeleteClipboardHistoryEntry(string id) => false;
    void ClearClipboardHistory() { }

    NotificationFeedSnapshot GetNotificationFeed() =>
        new([], new Dictionary<string, NotificationDeviceStatus>(), false, null);
    void SetNotificationMirrorForDevice(string deviceId, bool enabled) { }
    bool IsNotificationMirrorEnabledForDevice(string deviceId) => false;
    bool IsNotificationsPaused => false;
    void SetNotificationsPaused(bool paused) { }
    bool RequestNotificationSnapshot(string deviceId) => false;
    bool RequestNotificationEnable(string deviceId) => false;
    (bool Sent, string? ErrorMessage) DismissNotification(string notificationId) => (false, "Not supported.");
    (bool Sent, string? ErrorMessage) MarkNotificationAsRead(string notificationId) => (false, "Not supported.");
    (bool Sent, string? ErrorMessage) ReplyToNotification(string notificationId, string replyText) => (false, "Not supported.");
    (int QueuedCount, int ChunkCount, string? ErrorMessage) DismissAllNotifications(string deviceId) => (0, 0, "Not supported.");
    void ClearNotificationFeed(string? deviceId = null) { }

    IReadOnlyDictionary<string, DeviceTelemetryState> GetDeviceTelemetrySnapshots() =>
        new Dictionary<string, DeviceTelemetryState>();
    DeviceTelemetryState? GetDeviceTelemetrySnapshot(string? deviceId) => null;
    bool IsDeviceTelemetryEnabledForDevice(string deviceId) => true;
    void SetDeviceTelemetryEnabledForDevice(string deviceId, bool enabled) { }
    (bool Sent, string? Message) RequestDeviceTelemetryRefresh(string deviceId) => (false, "Not supported.");

    IReadOnlyDictionary<string, DeviceMediaState> GetMediaStates() =>
        new Dictionary<string, DeviceMediaState>();
    DeviceMediaState? GetMediaState(string? deviceId) => null;
    bool IsMediaControlsEnabledForDevice(string deviceId) => false;
    void SetMediaControlsEnabledForDevice(string deviceId, bool enabled) { }
    bool IsMediaDisplayPausedLocally => false;
    void SetMediaDisplayPausedLocally(bool paused) { }
    bool HideMediaMetadata => false;
    void SetHideMediaMetadata(bool hide) { }
    bool SelectMediaSession(string deviceId, string? sessionKey) => false;
    (bool Sent, string? ErrorMessage) SendMediaCommand(string deviceId, string sessionKey, string command, long? positionMs = null, long? deltaMs = null) => (false, "Not supported.");
    (bool Sent, string? Message) RequestMediaRefresh(string deviceId) => (false, "Not supported.");

    IReadOnlyDictionary<string, DeviceControlsSnapshot> GetDeviceControlSnapshots() =>
        new Dictionary<string, DeviceControlsSnapshot>();
    DeviceControlsSnapshot? GetDeviceControlSnapshot(string? deviceId) => null;
    bool IsDeviceControlsEnabledForDevice(string deviceId) => false;
    void SetDeviceControlsEnabledForDevice(string deviceId, bool enabled) { }
    (bool Sent, string? ErrorMessage) SendDeviceControlCommand(
        string deviceId, string target, string action, int? intValue = null, bool? boolValue = null, string? modeValue = null) => (false, "Not supported.");
    (bool Sent, string? Message) RequestDeviceControlsRefresh(string deviceId) => (false, "Not supported.");

    DeviceFindPhoneState GetFindPhoneSnapshot(string? deviceId) =>
        new(deviceId ?? string.Empty, false, false, false, 0, false, "Not supported.");
    (bool Sent, string Message) TriggerFindPhoneRing(string deviceId, int durationSeconds = 60, bool flashTorch = false) =>
        (false, "Not supported.");
    (bool Sent, string Message) StopFindPhoneRing(string deviceId) =>
        (false, "Not supported.");

    Nexus.Runtime.Calls.DeviceCallsSnapshot GetCallsSnapshot(string? deviceId) =>
        new(deviceId ?? string.Empty, false, false, false, null, [], [], null, false, "Not supported.", false);
    bool IsCallsEnabledForDevice(string deviceId) => false;
    void SetCallsEnabledForDevice(string deviceId, bool enabled) { }
    (bool Sent, string? ErrorMessage) DialPhoneNumber(string deviceId, string phoneNumber, string? provider = null, string? simId = null) =>
        (false, "Not supported.");
    (bool Sent, string? ErrorMessage) OpenSmsForNumber(string deviceId, string phoneNumber, string? provider = null) =>
        (false, "Not supported.");
    Task<(bool Sent, string? ErrorMessage)> AnswerPhoneCallAsync(string deviceId) =>
        Task.FromResult<(bool, string?)>((false, "Not supported."));
    (bool Sent, string? ErrorMessage) EndPhoneCall(string deviceId) =>
        (false, "Not supported.");
    Nexus.Runtime.Calls.CallsAudioState? GetCallsAudioState() => null;
    void RequestCallAudio(string deviceId, Calls.CallAudioTarget target) { }
    (bool Success, string? ErrorMessage) SetCallMicrophoneMuted(bool muted) =>
        (false, "Not supported.");
    void SetPreferredCallAudioDevices(string? speakerId, string? micId) { }
    (bool Sent, string? Message) RequestCallsRefresh(string deviceId) =>
        (false, "Not supported.");

    PcRemoteDeviceSnapshot GetPcRemoteSnapshot(string? deviceId) =>
        new(deviceId ?? string.Empty, false, false, 0, false, "Not supported.");
    bool IsPcRemoteEnabledForDevice(string deviceId) => false;
    void SetPcRemoteEnabledForDevice(string deviceId, bool enabled) { }
    void SetPcRemotePowerActionsEnabledForDevice(string deviceId, bool enabled) { }
    void StopPcRing() { }
    void DismissFindPcAlert() { }

    ScreenMirrorStatusSnapshot GetScreenMirrorStatus() =>
        new(ScreenMirrorState.Standby, null, null, 0, 0, 0, 0, null);
    bool RequestStartScreenMirror(string deviceId, int maxLongEdge = 1280, int targetFps = 30, int bitrateBps = 4_000_000) => false;
    void StopScreenMirrorSession(string reason = "Stopped on Windows.") { }
    void SetScreenMirrorAudioMuted(bool muted) { }
    bool StartMirrorControl(string mirrorId) => false;
    void StopMirrorControl(string mirrorId) { }
    bool SendMirrorInput(string mirrorId, MirrorInput input) => false;

    PcDisplayStatusSnapshot GetPcDisplayStatus() =>
        new(false, null, null, 0, 0, 0, false, [], "Standby");
    (bool Started, string Message) StartPcDisplayCast(string deviceId, string? displayId = null) =>
        (false, "Not supported.");
    void StopPcDisplayCast(string reason = "Stopped on Windows.") { }

    WebcamStatusSnapshot GetWebcamStatus() => new(
        WebcamSessionState.Standby, null, null, null, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null);
    WebcamRemoteState GetWebcamRemoteState() => new();
    void StopWebcamSession(string reason = "Stopped on Windows.") { }
    void SetWebcamPreviewEnabled(bool enabled) { }
    CrossControlDiagnosticsSnapshot GetCrossControlDiagnostics(string deviceId) => new();
    CrossControlRuntimeState GetCrossControlState() => new();
    void UpdateCrossControlConfig(CrossControlConfig config) { }
    void StopCrossControl(string reason = "emergency_stop") { }
    event Action? CrossControlStateChanged { add { } remove { } }
    bool SendWebcamStartRequest(string deviceId, string preset = "balanced", string facing = "back") => false;
    bool SendWebcamRemoteCommand(string command, string? value = null) => false;
    void SetWebcamOrientationOptions(bool autoOrientation, int manualRotationOffset, bool outputMirror) { }
    void SetWebcamFillFrameMode(bool fillFrame) { }

    AudioBridgeStatusSnapshot GetAudioBridgeStatus() => new(false, null, null, false, null);
    bool StartAudioBridgeSession(string deviceId, string mode, out string? error)
    {
        error = "Not supported.";
        return false;
    }
    void StopAudioBridgeSession(string reason = "Stopped on Windows.") { }

    PhoneStorageDeviceSnapshot GetPhoneStorageSnapshot(string? deviceId) =>
        new(deviceId ?? string.Empty, false, false, null, "Not supported.", string.Empty, null, [], false, null);
    bool RequestPhoneStorageAccessStatus(string deviceId) => false;
    bool ListPhoneStorageDirectory(string deviceId, string path, bool forceRefresh = false) => false;
    (bool Sent, string? ErrorMessage) DownloadFromPhoneStorage(
        string deviceId,
        IReadOnlyList<string> paths,
        string destinationDirectory,
        bool isClipboardCopy = false) => (false, "Not supported.");
    PhoneGalleryDeviceSnapshot GetPhoneGallerySnapshot(string? deviceId) =>
        new(deviceId ?? string.Empty, false, false, "none", "Not supported.", "all", null, string.Empty, "date_desc", [], [], false, false, null);
    bool RequestPhoneGalleryAccessStatus(string deviceId) => false;
    bool RequestPhoneGalleryAlbums(string deviceId) => false;
    bool ListPhoneGalleryMedia(
        string deviceId,
        string collection,
        string? albumId = null,
        string? searchQuery = null,
        string sortOrder = "date_desc",
        bool append = false) => false;
    bool LoadNextPhoneGalleryPage(string deviceId) => false;
    bool RequestPhoneGalleryThumbnail(string deviceId, string itemId, string mediaType) => false;
    byte[]? GetPhoneGalleryThumbnail(string deviceId, string itemId) => null;
    (bool Sent, string? ErrorMessage) DownloadPhoneGalleryMedia(
        string deviceId,
        IReadOnlyList<string> itemIds,
        string destinationDirectory) => (false, "Not supported.");
    (bool Sent, string? ErrorMessage) PreviewPhoneGalleryMedia(string deviceId, string itemId, int size = 1600) => (false, "Not supported.");
    (bool Sent, string? ErrorMessage) SharePhoneGalleryMedia(
        string deviceId,
        IReadOnlyList<string> itemIds) => (false, "Not supported.");
    void CancelGalleryImage(string deviceId, string? thumbnailId = null) { }
}
