using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nexus.Core.Protocol;

/// <summary>
/// Shared JSON serialization settings ensuring a consistent camelCase contract
/// across C# (.NET) and Kotlin (Android) implementations.
/// </summary>
public static class ProtocolJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };
}

/// <summary>
/// Standardized protocol message type identifiers.
/// </summary>
public static class MessageTypes
{
    public const string Hello = "hello";
    public const string Welcome = "welcome";
    public const string Error = "error";
    public const string Ping = "ping";
    public const string Pong = "pong";

    // Challenge-response authentication
    public const string AuthChallenge = "auth.challenge";
    public const string AuthResponse = "auth.response";
    public const string AuthOk = "auth.ok";

    // Pairing ceremony
    public const string PairRequest = "pair.request";
    public const string PairChallenge = "pair.challenge";
    public const string PairCommit = "pair.commit";
    public const string PairAck = "pair.ack";
    public const string PairAbort = "pair.abort";

    // Application messages
    public const string ChatMessage = "chat.message";

    // Explicit session control
    public const string SessionDisconnect = "session.disconnect";
    public const string SessionDisconnectAck = "session.disconnect.ack";
    public const string HostStopping = "host.stopping";

    // Phase 5A file transfer control plane
    public const string FileOffer = "file.offer";
    public const string FileAccept = "file.accept";
    public const string FileReject = "file.reject";
    public const string FileProgress = "file.progress";
    public const string FileCancel = "file.cancel";
    public const string FileComplete = "file.complete";
    public const string FileFailed = "file.failed";

    // Phase 5D resumable transfer control plane
    public const string FilePause = "file.pause";
    public const string FileResume = "file.resume";

    // Phase 6A universal clipboard sync
    public const string ClipboardSync = "clipboard.sync";
    public const string ClipboardAck = "clipboard.ack";

    // Feature 9 notification mirroring
    public const string NotificationStatus = "notification.status";
    public const string NotificationPost = "notification.post";
    public const string NotificationRemove = "notification.remove";
    public const string NotificationSync = "notification.sync";
    public const string NotificationDismiss = "notification.dismiss";
    public const string NotificationDismissAll = "notification.dismiss_all";
    public const string NotificationDismissAck = "notification.dismiss.ack";
    public const string NotificationMarkRead = "notification.mark_read";
    public const string NotificationMarkReadAck = "notification.mark_read.ack";
    public const string NotificationReply = "notification.reply";
    public const string NotificationReplyAck = "notification.reply.ack";

    // Feature 10 device information and battery telemetry
    public const string DeviceInfoSnapshot = "device.info.snapshot";
    public const string DeviceInfoUpdate = "device.info.update";
    public const string DeviceInfoStatus = "device.info.status";
    public const string DeviceInfoRequest = "device.info.request";

    // Feature 11 media controls
    public const string MediaStatus = "media.status";
    public const string MediaState = "media.state";
    public const string MediaArtwork = "media.artwork";
    public const string MediaCommand = "media.command";
    public const string MediaCommandAck = "media.command.ack";
    public const string MediaRequest = "media.request";

    // Device controls (Phone controls)
    public const string DeviceControlsStatus = "device.controls.status";
    public const string DeviceControlsState = "device.controls.state";
    public const string DeviceControlsCommand = "device.controls.command";
    public const string DeviceControlsCommandAck = "device.controls.command.ack";
    public const string DeviceControlsRequest = "device.controls.request";

    // Find phone
    public const string DeviceFindStatus = "device.find.status";
    public const string DeviceFindCommand = "device.find.command";
    public const string DeviceFindCommandAck = "device.find.command.ack";

    // PC remote controls (Android -> Windows)
    public const string PcRemoteStatus = "pc.remote.status";
    public const string PcRemoteState = "pc.remote.state";
    public const string PcRemoteCommand = "pc.remote.command";
    public const string PcRemoteCommandAck = "pc.remote.command.ack";
    public const string PcRemoteRequest = "pc.remote.request";

    // Screen mirroring (Android -> Windows)
    public const string ScreenMirrorStartRequest = "screen.mirror.start.request";
    public const string ScreenMirrorSessionAccept = "screen.mirror.session.accept";
    public const string ScreenMirrorSessionReject = "screen.mirror.session.reject";
    public const string ScreenMirrorSessionStop = "screen.mirror.session.stop";
    public const string ScreenMirrorKeyframeRequest = "screen.mirror.keyframe.request";
    public const string ScreenMirrorState = "screen.mirror.state";

    // PC Display cast / Second screen (Windows -> Android)
    public const string PcDisplaySessionRequest = "pc.display.session.request";
    public const string PcDisplaySessionAccept = "pc.display.session.accept";
    public const string PcDisplaySessionReject = "pc.display.session.reject";
    public const string PcDisplaySessionStop = "pc.display.session.stop";
    public const string PcDisplayState = "pc.display.state";
    public const string PcDisplayInput = "pc.display.input";

    // Phone calls & contacts
    public const string CallsStatus = "calls.status";
    public const string CallsSnapshot = "calls.snapshot";
    public const string CallsLiveState = "calls.live_state";
    public const string CallsCommand = "calls.command";
    public const string CallsCommandAck = "calls.command.ack";
    public const string CallsRequest = "calls.request";

    // Phone Storage
    public const string PhoneStorageAccessRequest = "phone.storage.access.request";
    public const string PhoneStorageAccessStatus = "phone.storage.access.status";
    public const string PhoneStorageListRequest = "phone.storage.list.request";
    public const string PhoneStorageListCancel = "phone.storage.list.cancel";
    public const string PhoneStorageListResponse = "phone.storage.list.response";
    public const string PhoneStorageDownloadRequest = "phone.storage.download.request";
    public const string PhoneStorageDownloadResponse = "phone.storage.download.response";
    public const string PhoneGalleryAccessRequest = "phone.gallery.access.request";
    public const string PhoneGalleryAccessStatus = "phone.gallery.access.status";
    public const string PhoneGalleryListRequest = "phone.gallery.list.request";
    public const string PhoneGalleryListResponse = "phone.gallery.list.response";
    public const string PhoneGalleryAlbumsRequest = "phone.gallery.albums.request";
    public const string PhoneGalleryAlbumsResponse = "phone.gallery.albums.response";
    public const string PhoneGalleryThumbnailRequest = "phone.gallery.thumbnail.request";
    public const string PhoneGalleryThumbnailResponse = "phone.gallery.thumbnail.response";
    public const string PhoneGalleryTransferRequest = "phone.gallery.transfer.request";
    public const string PhoneGalleryTransferResponse = "phone.gallery.transfer.response";

    // Windows PC storage browser (Android -> Windows)
    public const string PcStorageListRequest = "pc.storage.list.request";
    public const string PcStorageListResponse = "pc.storage.list.response";
    public const string PcStorageDownloadRequest = "pc.storage.download.request";
    public const string PcStorageDownloadResponse = "pc.storage.download.response";
}

public static class Capabilities
{
    public const string ChatV1 = "chat.v1";
    public const string FileTransferV1 = "file.transfer.v1";
    public const string FileTransferV2 = "file.transfer.v2";
    public const string ClipboardV1 = "clipboard.v1";
    public const string ClipboardSyncV1 = "clipboard.sync.v1";
    public const string ClipboardMediaV1 = "clipboard.media.v1";
    public const string NotificationsV1 = "notifications.v1";
    public const string DeviceInfoV1 = "device.info.v1";
    public const string MediaControlsV1 = "media.controls.v1";
    public const string DeviceControlsV1 = "device.controls.v1";
    public const string DeviceFindV1 = "device.find.v1";
    public const string PcRemoteV1 = "pc.remote.v1";
    public const string ScreenMirrorV1 = "screen.mirror.v1";
    public const string PcDisplayV1 = "pc.display.v1";
    public const string CallsV1 = "calls.v1";
    public const string PhoneStorageV1 = "phone.storage.v1";
    public const string PhoneGalleryV1 = "phone.gallery.v1";
    public const string PcStorageV1 = "pc.storage.v1";
}

/// <summary>
/// Standardized error codes returned in <see cref="ErrorPayload"/>.
/// </summary>
public static class ProtocolErrorCodes
{
    public const string IncompatibleVersion = "incompatible_version";
    public const string InvalidEnvelope = "invalid_envelope";
    public const string Unauthorized = "unauthorized";
    public const string Forbidden = "forbidden";
    public const string DeviceRevoked = "device_revoked";
    public const string RateLimited = "rate_limited";
    public const string PairingExpired = "pairing_expired";
    public const string PairingRejected = "pairing_rejected";
    public const string UnsupportedType = "unsupported_type";
    public const string PayloadTooLarge = "payload_too_large";
    public const string InternalError = "internal_error";
}

/// <summary>
/// Lifecycle states for a Nexus peer connection.
/// </summary>
public enum ConnectionState
{
    Disconnected,
    Discovering,
    Connecting,
    PinningVerified,
    Authenticating,
    PairedReady,
    Reconnecting,
    Revoked,
    Failed
}

/// <summary>
/// Versioned JSON envelope carried by all Nexus Phase 3+ control and application messages.
/// </summary>
public sealed record ProtocolEnvelope(
    int V,
    string Type,
    string Id,
    DateTimeOffset TimestampUtc,
    JsonElement? Payload = null,
    string? ReplyTo = null);

/// <summary>
/// Capability and version advertisement sent by the initiating peer.
/// Note: Advertised capabilities express feature compatibility only, never authorization.
/// </summary>
public sealed record HelloPayload(
    int ProtocolVersion,
    int MinProtocolVersion,
    string DeviceId,
    string DeviceName,
    string DeviceKind,
    string OsVersion,
    IReadOnlyList<string> Capabilities);

/// <summary>
/// Capability and version response sent by the accepting peer.
/// Note: Advertised capabilities express feature compatibility only, never authorization.
/// </summary>
public sealed record WelcomePayload(
    int SelectedVersion,
    int ProtocolVersion,
    int MinProtocolVersion,
    string DeviceId,
    string DeviceName,
    string DeviceKind,
    string OsVersion,
    IReadOnlyList<string> Capabilities);

/// <summary>
/// Structured error payload with optional correlation via envelope <c>replyTo</c>.
/// </summary>
public sealed record ErrorPayload(
    string Code,
    string Message,
    bool Retryable = false);

/// <summary>
/// Challenge issued by the server during device authentication, bound to the WebSocket session and expiry.
/// </summary>
public sealed record AuthChallengePayload(
    string NonceBase64,
    string ServerDeviceId,
    DateTimeOffset ExpiresAtUtc,
    string? SessionId = null);

public sealed record AuthResponsePayload(
    string DeviceId,
    string SignatureBase64,
    DateTimeOffset TimestampUtc);

public sealed record AuthOkPayload(
    string DeviceId,
    string ServerDeviceId);

public sealed record PairRequestPayload(
    string PairingId,
    string DeviceId,
    string DeviceName,
    string DeviceKind,
    string PublicKeySpkiBase64,
    string HmacProofBase64);

public sealed record PairChallengePayload(
    string PairingId,
    string NonceBase64,
    string ServerDeviceId,
    DateTimeOffset ExpiresAtUtc);

public sealed record PairCommitPayload(
    string PairingId,
    string DeviceId,
    string SignatureBase64);

public sealed record PairAckPayload(
    string PairingId,
    string HostDeviceId,
    string HostName,
    string HostPublicKeySpkiBase64,
    string HostSignatureBase64);

public sealed record PairAbortPayload(
    string PairingId,
    string Reason);

public sealed record QrPairingPayload(
    int V,
    string PairingId,
    string Secret,
    string HostDeviceId,
    string HostName,
    string HostPublicKey,
    string TlsCertSha256,
    IReadOnlyList<string> Endpoints,
    DateTimeOffset ExpiresAtUtc);

public sealed record SessionDisconnectPayload(
    string? Reason = null,
    bool SuppressAutoReconnect = true);

public sealed record HostStoppingPayload(
    string? Reason = null);

public sealed record ChatMessagePayload(
    string Sender,
    string Text);

public enum FileTransferState
{
    Queued,
    Offered,
    Accepted,
    Transferring,
    Verifying,
    Completed,
    Rejected,
    Cancelled,
    Failed,
    Interrupted,
    Paused,
    Disconnected,
    Recovering
}

public enum FileTransferDirection
{
    WindowsToAndroid,
    AndroidToWindows
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FileCollisionPolicy
{
    Rename,
    Replace,
    Skip
}

public sealed record FileOfferPayload(
    string TransferId,
    string FileName,
    long FileSizeBytes,
    string? MimeType = null,
    string? Sha256Hex = null,
    string? BatchId = null,
    int? BatchIndex = null,
    int? BatchTotalFiles = null,
    long? BatchTotalBytes = null,
    string? RelativePath = null,
    bool IsDirectory = false,
    string? SourceFingerprint = null,
    long? ResumeFromOffset = null,
    FileCollisionPolicy? CollisionPolicy = null,
    string? ClipboardAction = null);

public sealed record FileAcceptPayload(
    string TransferId,
    string? TransferToken = null,
    DateTimeOffset? ExpiresAtUtc = null,
    long? ResumeOffsetBytes = null,
    bool? Skipped = null);

public sealed record FileRejectPayload(
    string TransferId,
    string? Reason = null);

public sealed record FileProgressPayload(
    string TransferId,
    long BytesTransferred,
    long TotalBytes,
    long SpeedBytesPerSec,
    long? EtaSeconds = null);

public sealed record FileCancelPayload(
    string TransferId,
    string? Reason = null);

public sealed record FilePausePayload(
    string TransferId,
    string? Reason = null);

public sealed record FileResumePayload(
    string TransferId,
    string? SourceFingerprint = null,
    long? ExpectedOffsetBytes = null);

public sealed record FileCompletePayload(
    string TransferId,
    long BytesTransferred,
    string Sha256Hex,
    bool Verified = false);

public sealed record FileFailedPayload(
    string TransferId,
    string Code,
    string Message);

public static class ClipboardAckStatuses
{
    public const string Applied = "applied";
    public const string PendingManualCopy = "pending_manual_copy";
    public const string Rejected = "rejected";
    public const string Unsupported = "unsupported";
}

public static class ClipboardTransferActions
{
    public const string ClipboardImage = "clipboard_image";
    public const string ClipboardFiles = "clipboard_files";
}

public sealed record ClipboardSyncPayload(
    string SyncId,
    string ContentType,
    string Text,
    string ContentHash,
    string OriginDeviceId,
    bool IsSensitive = false,
    long SequenceNumber = 1,
    DateTimeOffset? CreatedAtUtc = null,
    string? HtmlText = null);

public sealed record ClipboardAckPayload(
    string SyncId,
    bool Applied,
    string? Reason = null,
    string? Status = null);

public static class NotificationMirrorStatuses
{
    public const string Connected = "connected";
    public const string ListenerDisconnected = "listener_disconnected";
    public const string PermissionDenied = "permission_denied";
    public const string Paused = "paused";
    public const string Disabled = "disabled";
}

public static class NotificationRemoveReasons
{
    public const string UserDismissed = "user_dismissed";
    public const string MarkedRead = "marked_read";
    public const string Canceled = "canceled";
    public const string AppBlocked = "app_blocked";
    public const string CapEvicted = "cap_evicted";
    public const string Expired = "expired";
}

public static class NotificationDismissAckStatuses
{
    public const string Accepted = "accepted";
    public const string NotFound = "not_found";
    public const string NotClearable = "not_clearable";
    public const string ListenerDisconnected = "listener_disconnected";
    public const string PermissionDenied = "permission_denied";
    public const string SyncDisabled = "sync_disabled";
    public const string Paused = "paused";
    public const string Failed = "failed";
}

public static class NotificationReplyAckStatuses
{
    public const string Sent = "sent";
    public const string NotFound = "not_found";
    public const string NotReplyable = "not_replyable";
    public const string ListenerDisconnected = "listener_disconnected";
    public const string PermissionDenied = "permission_denied";
    public const string SyncDisabled = "sync_disabled";
    public const string Paused = "paused";
    public const string Failed = "failed";
}

public static class NotificationSyncActions
{
    public const string RequestSnapshot = "request_snapshot";
    public const string RequestEnable = "request_enable";
    public const string Snapshot = "snapshot";
}

public static class NotificationSyncStages
{
    public const string Begin = "begin";
    public const string ManifestChunk = "manifest_chunk";
    public const string End = "end";
    public const string Abort = "abort";
}

public sealed record NotificationStatusPayload(
    string Status,
    bool ListenerBound,
    bool PermissionGranted,
    bool MirroringEnabled,
    bool Paused,
    bool HideContent,
    long SequenceNumber,
    string UpdatedAtUtc);

public sealed record NotificationPostPayload(
    string NotificationKey,
    string PackageName,
    string AppName,
    string? Title,
    string? Text,
    string? SubText,
    string PostedAtUtc,
    bool CanDismiss,
    string ContentHash,
    long SequenceNumber,
    bool IsSnapshot = false,
    string? SyncId = null,
    bool CanReply = false,
    string? ReplyActionLabel = null,
    string? AppIconBase64 = null);

public sealed record NotificationRemovePayload(
    IReadOnlyList<string> NotificationKeys,
    string Reason,
    long SequenceNumber);

public sealed record NotificationSyncPayload(
    string Action,
    string? Stage = null,
    string? SyncId = null,
    int? ExpectedItemCount = null,
    int? SentItemCount = null,
    int? TotalSnapshotKeys = null,
    int? ChunkIndex = null,
    int? TotalManifestChunks = null,
    IReadOnlyList<string>? SnapshotKeys = null,
    bool? Complete = null,
    bool? TruncatedBeyondCap = null,
    string? Reason = null,
    long? SequenceNumber = null);

public sealed record NotificationDismissPayload(
    string NotificationKey);

public sealed record NotificationDismissAllPayload(
    IReadOnlyList<string> NotificationKeys);

public sealed record NotificationDismissResultPayload(
    string NotificationKey,
    string Status,
    string? Reason = null);

public sealed record NotificationDismissAckPayload(
    IReadOnlyList<NotificationDismissResultPayload> Results,
    long SequenceNumber);

public sealed record NotificationReplyPayload(
    string NotificationKey,
    string ReplyText);

public sealed record NotificationReplyAckPayload(
    string NotificationKey,
    string Status,
    long SequenceNumber,
    string? Reason = null);
