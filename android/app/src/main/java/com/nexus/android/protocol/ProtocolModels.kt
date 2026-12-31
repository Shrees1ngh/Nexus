package com.nexus.android.protocol

import kotlinx.serialization.ExperimentalSerializationApi
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement

@OptIn(ExperimentalSerializationApi::class)
object ProtocolJson {
    val json: Json = Json {
        ignoreUnknownKeys = true
        encodeDefaults = true
        explicitNulls = false
    }
}

object MessageTypes {
    const val HELLO = "hello"
    const val WELCOME = "welcome"
    const val ERROR = "error"
    const val PING = "ping"
    const val PONG = "pong"

    const val AUTH_CHALLENGE = "auth.challenge"
    const val AUTH_RESPONSE = "auth.response"
    const val AUTH_OK = "auth.ok"

    const val PAIR_REQUEST = "pair.request"
    const val PAIR_CHALLENGE = "pair.challenge"
    const val PAIR_COMMIT = "pair.commit"
    const val PAIR_ACK = "pair.ack"
    const val PAIR_ABORT = "pair.abort"

    const val CHAT_MESSAGE = "chat.message"

    const val SESSION_DISCONNECT = "session.disconnect"
    const val SESSION_DISCONNECT_ACK = "session.disconnect.ack"
    const val HOST_STOPPING = "host.stopping"

    const val FILE_OFFER = "file.offer"
    const val FILE_ACCEPT = "file.accept"
    const val FILE_REJECT = "file.reject"
    const val FILE_PROGRESS = "file.progress"
    const val FILE_CANCEL = "file.cancel"
    const val FILE_COMPLETE = "file.complete"
    const val FILE_FAILED = "file.failed"
    const val FILE_PAUSE = "file.pause"
    const val FILE_RESUME = "file.resume"
    const val CLIPBOARD_SYNC = "clipboard.sync"
    const val CLIPBOARD_ACK = "clipboard.ack"

    const val NOTIFICATION_STATUS = "notification.status"
    const val NOTIFICATION_POST = "notification.post"
    const val NOTIFICATION_REMOVE = "notification.remove"
    const val NOTIFICATION_SYNC = "notification.sync"
    const val NOTIFICATION_DISMISS = "notification.dismiss"
    const val NOTIFICATION_DISMISS_ALL = "notification.dismiss_all"
    const val NOTIFICATION_DISMISS_ACK = "notification.dismiss.ack"
    const val NOTIFICATION_MARK_READ = "notification.mark_read"
    const val NOTIFICATION_MARK_READ_ACK = "notification.mark_read.ack"
    const val NOTIFICATION_REPLY = "notification.reply"
    const val NOTIFICATION_REPLY_ACK = "notification.reply.ack"

    const val DEVICE_INFO_SNAPSHOT = "device.info.snapshot"
    const val DEVICE_INFO_UPDATE = "device.info.update"
    const val DEVICE_INFO_STATUS = "device.info.status"
    const val DEVICE_INFO_REQUEST = "device.info.request"

    const val MEDIA_STATUS = "media.status"
    const val MEDIA_STATE = "media.state"
    const val MEDIA_ARTWORK = "media.artwork"
    const val MEDIA_COMMAND = "media.command"
    const val MEDIA_COMMAND_ACK = "media.command.ack"
    const val MEDIA_REQUEST = "media.request"

    const val DEVICE_CONTROLS_STATUS = "device.controls.status"
    const val DEVICE_CONTROLS_STATE = "device.controls.state"
    const val DEVICE_CONTROLS_COMMAND = "device.controls.command"
    const val DEVICE_CONTROLS_COMMAND_ACK = "device.controls.command.ack"
    const val DEVICE_CONTROLS_REQUEST = "device.controls.request"

    const val DEVICE_FIND_STATUS = "device.find.status"
    const val DEVICE_FIND_COMMAND = "device.find.command"
    const val DEVICE_FIND_COMMAND_ACK = "device.find.command.ack"

    const val PC_REMOTE_STATUS = "pc.remote.status"
    const val PC_REMOTE_STATE = "pc.remote.state"
    const val PC_REMOTE_COMMAND = "pc.remote.command"
    const val PC_REMOTE_COMMAND_ACK = "pc.remote.command.ack"
    const val PC_REMOTE_REQUEST = "pc.remote.request"

    const val SCREEN_MIRROR_START_REQUEST = "screen.mirror.start.request"
    const val SCREEN_MIRROR_SESSION_ACCEPT = "screen.mirror.session.accept"
    const val SCREEN_MIRROR_SESSION_REJECT = "screen.mirror.session.reject"
    const val SCREEN_MIRROR_SESSION_STOP = "screen.mirror.session.stop"
    const val SCREEN_MIRROR_KEYFRAME_REQUEST = "screen.mirror.keyframe.request"
    const val SCREEN_MIRROR_STATE = "screen.mirror.state"

    const val PC_DISPLAY_SESSION_REQUEST = "pc.display.session.request"
    const val PC_DISPLAY_SESSION_ACCEPT = "pc.display.session.accept"
    const val PC_DISPLAY_SESSION_REJECT = "pc.display.session.reject"
    const val PC_DISPLAY_SESSION_STOP = "pc.display.session.stop"
    const val PC_DISPLAY_STATE = "pc.display.state"
    const val PC_DISPLAY_INPUT = "pc.display.input"

    const val CALLS_STATUS = "calls.status"
    const val CALLS_SNAPSHOT = "calls.snapshot"
    const val CALLS_LIVE_STATE = "calls.live_state"
    const val CALLS_COMMAND = "calls.command"
    const val CALLS_COMMAND_ACK = "calls.command.ack"
    const val CALLS_REQUEST = "calls.request"

    // Phone Storage
    const val PHONE_STORAGE_ACCESS_REQUEST = "phone.storage.access.request"
    const val PHONE_STORAGE_ACCESS_STATUS = "phone.storage.access.status"

    const val PHONE_STORAGE_LIST_REQUEST = "phone.storage.list.request"
    const val PHONE_STORAGE_LIST_CANCEL = "phone.storage.list.cancel"
    const val PHONE_STORAGE_LIST_RESPONSE = "phone.storage.list.response"
    const val PHONE_STORAGE_DOWNLOAD_REQUEST = "phone.storage.download.request"
    const val PHONE_STORAGE_DOWNLOAD_RESPONSE = "phone.storage.download.response"
    const val PHONE_GALLERY_ACCESS_REQUEST = "phone.gallery.access.request"
    const val PHONE_GALLERY_ACCESS_STATUS = "phone.gallery.access.status"
    const val PHONE_GALLERY_LIST_REQUEST = "phone.gallery.list.request"
    const val PHONE_GALLERY_LIST_RESPONSE = "phone.gallery.list.response"
    const val PHONE_GALLERY_ALBUMS_REQUEST = "phone.gallery.albums.request"
    const val PHONE_GALLERY_ALBUMS_RESPONSE = "phone.gallery.albums.response"
    const val PHONE_GALLERY_THUMBNAIL_REQUEST = "phone.gallery.thumbnail.request"
    const val PHONE_GALLERY_THUMBNAIL_RESPONSE = "phone.gallery.thumbnail.response"
    const val PHONE_GALLERY_TRANSFER_REQUEST = "phone.gallery.transfer.request"
    const val PHONE_GALLERY_TRANSFER_RESPONSE = "phone.gallery.transfer.response"
    const val PC_STORAGE_LIST_REQUEST = "pc.storage.list.request"
    const val PC_STORAGE_LIST_RESPONSE = "pc.storage.list.response"
    const val PC_STORAGE_DOWNLOAD_REQUEST = "pc.storage.download.request"
    const val PC_STORAGE_DOWNLOAD_RESPONSE = "pc.storage.download.response"
}

object Capabilities {
    const val CHAT_V1 = "chat.v1"
    const val FILE_TRANSFER_V1 = "file.transfer.v1"
    const val FILE_TRANSFER_V2 = "file.transfer.v2"
    const val CLIPBOARD_V1 = "clipboard.v1"
    const val CLIPBOARD_SYNC_V1 = "clipboard.sync.v1"
    const val CLIPBOARD_MEDIA_V1 = "clipboard.media.v1"
    const val NOTIFICATIONS_V1 = "notifications.v1"
    const val DEVICE_INFO_V1 = "device.info.v1"
    const val MEDIA_CONTROLS_V1 = "media.controls.v1"
    const val DEVICE_CONTROLS_V1 = "device.controls.v1"
    const val DEVICE_FIND_V1 = "device.find.v1"
    const val PC_REMOTE_V1 = "pc.remote.v1"
    const val SCREEN_MIRROR_V1 = "screen.mirror.v1"
    const val PC_DISPLAY_V1 = "pc.display.v1"
    const val CALLS_V1 = "calls.v1"
    const val PHONE_STORAGE_V1 = "phone.storage.v1"
    const val PHONE_GALLERY_V1 = "phone.gallery.v1"
    const val PC_STORAGE_V1 = "pc.storage.v1"
}

object ProtocolErrorCodes {
    const val INCOMPATIBLE_VERSION = "incompatible_version"
    const val INVALID_ENVELOPE = "invalid_envelope"
    const val UNAUTHORIZED = "unauthorized"
    const val FORBIDDEN = "forbidden"
    const val DEVICE_REVOKED = "device_revoked"
    const val RATE_LIMITED = "rate_limited"
    const val PAIRING_EXPIRED = "pairing_expired"
    const val PAIRING_REJECTED = "pairing_rejected"
    const val UNSUPPORTED_TYPE = "unsupported_type"
    const val PAYLOAD_TOO_LARGE = "payload_too_large"
    const val INTERNAL_ERROR = "internal_error"
}

enum class ConnectionState {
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

@Serializable
data class ProtocolEnvelope(
    val v: Int,
    val type: String,
    val id: String,
    val timestampUtc: String,
    val payload: JsonElement? = null,
    val replyTo: String? = null
)

@Serializable
data class HelloPayload(
    val protocolVersion: Int,
    val minProtocolVersion: Int,
    val deviceId: String,
    val deviceName: String,
    val deviceKind: String,
    val osVersion: String,
    val capabilities: List<String>
)

@Serializable
data class WelcomePayload(
    val selectedVersion: Int,
    val protocolVersion: Int,
    val minProtocolVersion: Int,
    val deviceId: String,
    val deviceName: String,
    val deviceKind: String,
    val osVersion: String,
    val capabilities: List<String>
)

@Serializable
data class ErrorPayload(
    val code: String,
    val message: String,
    val retryable: Boolean = false
)

@Serializable
data class AuthChallengePayload(
    val nonceBase64: String,
    val serverDeviceId: String,
    val expiresAtUtc: String,
    val sessionId: String? = null
)

@Serializable
data class AuthResponsePayload(
    val deviceId: String,
    val signatureBase64: String,
    val timestampUtc: String
)

@Serializable
data class AuthOkPayload(
    val deviceId: String,
    val serverDeviceId: String
)

@Serializable
data class PairRequestPayload(
    val pairingId: String,
    val deviceId: String,
    val deviceName: String,
    val deviceKind: String,
    val publicKeySpkiBase64: String,
    val hmacProofBase64: String
)

@Serializable
data class PairChallengePayload(
    val pairingId: String,
    val nonceBase64: String,
    val serverDeviceId: String,
    val expiresAtUtc: String
)

@Serializable
data class PairCommitPayload(
    val pairingId: String,
    val deviceId: String,
    val signatureBase64: String
)

@Serializable
data class PairAckPayload(
    val pairingId: String,
    val hostDeviceId: String,
    val hostName: String,
    val hostPublicKeySpkiBase64: String,
    val hostSignatureBase64: String
)

@Serializable
data class PairAbortPayload(
    val pairingId: String,
    val reason: String
)

@Serializable
data class QrPairingPayload(
    val v: Int,
    val pairingId: String,
    val secret: String,
    val hostDeviceId: String,
    val hostName: String,
    val hostPublicKey: String,
    val tlsCertSha256: String,
    val endpoints: List<String>,
    val expiresAtUtc: String
)

@Serializable
data class ChatMessagePayload(
    val sender: String,
    val text: String
)

@Serializable
data class SessionDisconnectPayload(
    val reason: String? = null,
    val suppressAutoReconnect: Boolean = true
)

@Serializable
data class HostStoppingPayload(
    val reason: String? = null
)

enum class FileTransferState {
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

enum class FileTransferDirection {
    WindowsToAndroid,
    AndroidToWindows
}

@Serializable
enum class FileCollisionPolicy {
    Rename,
    Replace,
    Skip
}

@Serializable
data class FileOfferPayload(
    val transferId: String,
    val fileName: String,
    val fileSizeBytes: Long,
    val mimeType: String? = null,
    val sha256Hex: String? = null,
    val batchId: String? = null,
    val batchIndex: Int? = null,
    val batchTotalFiles: Int? = null,
    val batchTotalBytes: Long? = null,
    val relativePath: String? = null,
    val isDirectory: Boolean = false,
    val sourceFingerprint: String? = null,
    val resumeFromOffset: Long? = null,
    val collisionPolicy: FileCollisionPolicy? = null,
    val clipboardAction: String? = null
)

@Serializable
data class FileAcceptPayload(
    val transferId: String,
    val transferToken: String? = null,
    val expiresAtUtc: String? = null,
    val resumeOffsetBytes: Long? = null,
    val skipped: Boolean? = null
)

@Serializable
data class FileRejectPayload(
    val transferId: String,
    val reason: String? = null
)

@Serializable
data class FileProgressPayload(
    val transferId: String,
    val bytesTransferred: Long,
    val totalBytes: Long,
    val speedBytesPerSec: Long,
    val etaSeconds: Long? = null
)

@Serializable
data class FileCancelPayload(
    val transferId: String,
    val reason: String? = null
)

@Serializable
data class FilePausePayload(
    val transferId: String,
    val reason: String? = null
)

@Serializable
data class FileResumePayload(
    val transferId: String,
    val sourceFingerprint: String? = null,
    val expectedOffsetBytes: Long? = null
)

@Serializable
data class FileCompletePayload(
    val transferId: String,
    val bytesTransferred: Long,
    val sha256Hex: String,
    val verified: Boolean = false
)

@Serializable
data class FileFailedPayload(
    val transferId: String,
    val code: String,
    val message: String
)

object ClipboardAckStatuses {
    const val APPLIED = "applied"
    const val PENDING_MANUAL_COPY = "pending_manual_copy"
    const val REJECTED = "rejected"
    const val UNSUPPORTED = "unsupported"
}

object ClipboardTransferActions {
    const val CLIPBOARD_IMAGE = "clipboard_image"
    const val CLIPBOARD_FILES = "clipboard_files"
}

@Serializable
data class ClipboardSyncPayload(
    val syncId: String,
    val contentType: String,
    val text: String,
    val contentHash: String,
    val originDeviceId: String,
    val isSensitive: Boolean = false,
    val sequenceNumber: Long = 1L,
    val createdAtUtc: String? = null,
    val htmlText: String? = null
)

@Serializable
data class ClipboardAckPayload(
    val syncId: String,
    val applied: Boolean,
    val reason: String? = null,
    val status: String? = null
)

object NotificationMirrorStatuses {
    const val CONNECTED = "connected"
    const val LISTENER_DISCONNECTED = "listener_disconnected"
    const val PERMISSION_DENIED = "permission_denied"
    const val PAUSED = "paused"
    const val DISABLED = "disabled"
}

object NotificationRemoveReasons {
    const val USER_DISMISSED = "user_dismissed"
    const val MARKED_READ = "marked_read"
    const val CANCELED = "canceled"
    const val APP_BLOCKED = "app_blocked"
    const val CAP_EVICTED = "cap_evicted"
    const val EXPIRED = "expired"
}

object NotificationDismissAckStatuses {
    const val ACCEPTED = "accepted"
    const val NOT_FOUND = "not_found"
    const val NOT_CLEARABLE = "not_clearable"
    const val LISTENER_DISCONNECTED = "listener_disconnected"
    const val PERMISSION_DENIED = "permission_denied"
    const val SYNC_DISABLED = "sync_disabled"
    const val PAUSED = "paused"
    const val FAILED = "failed"
}

object NotificationReplyAckStatuses {
    const val SENT = "sent"
    const val NOT_FOUND = "not_found"
    const val NOT_REPLYABLE = "not_replyable"
    const val LISTENER_DISCONNECTED = "listener_disconnected"
    const val PERMISSION_DENIED = "permission_denied"
    const val SYNC_DISABLED = "sync_disabled"
    const val PAUSED = "paused"
    const val FAILED = "failed"
}

object NotificationSyncActions {
    const val REQUEST_SNAPSHOT = "request_snapshot"
    const val REQUEST_ENABLE = "request_enable"
    const val SNAPSHOT = "snapshot"
}

object NotificationSyncStages {
    const val BEGIN = "begin"
    const val MANIFEST_CHUNK = "manifest_chunk"
    const val END = "end"
    const val ABORT = "abort"
}

@Serializable
data class NotificationStatusPayload(
    val status: String,
    val listenerBound: Boolean,
    val permissionGranted: Boolean,
    val mirroringEnabled: Boolean,
    val paused: Boolean,
    val hideContent: Boolean,
    val sequenceNumber: Long,
    val updatedAtUtc: String
)

@Serializable
data class NotificationPostPayload(
    val notificationKey: String,
    val packageName: String,
    val appName: String,
    val title: String? = null,
    val text: String? = null,
    val subText: String? = null,
    val postedAtUtc: String,
    val canDismiss: Boolean,
    val contentHash: String,
    val sequenceNumber: Long,
    val isSnapshot: Boolean = false,
    val syncId: String? = null,
    val canReply: Boolean = false,
    val replyActionLabel: String? = null,
    val appIconBase64: String? = null
)

@Serializable
data class NotificationRemovePayload(
    val notificationKeys: List<String>,
    val reason: String,
    val sequenceNumber: Long
)

@Serializable
data class NotificationSyncPayload(
    val action: String,
    val stage: String? = null,
    val syncId: String? = null,
    val expectedItemCount: Int? = null,
    val sentItemCount: Int? = null,
    val totalSnapshotKeys: Int? = null,
    val chunkIndex: Int? = null,
    val totalManifestChunks: Int? = null,
    val snapshotKeys: List<String>? = null,
    val complete: Boolean? = null,
    val truncatedBeyondCap: Boolean? = null,
    val reason: String? = null,
    val sequenceNumber: Long? = null
)

@Serializable
data class NotificationDismissPayload(
    val notificationKey: String
)

@Serializable
data class NotificationDismissAllPayload(
    val notificationKeys: List<String>
)

@Serializable
data class NotificationDismissResultPayload(
    val notificationKey: String,
    val status: String,
    val reason: String? = null
)

@Serializable
data class NotificationDismissAckPayload(
    val results: List<NotificationDismissResultPayload>,
    val sequenceNumber: Long
)

// ----------------------------------------------------
// PHONE STORAGE
// ----------------------------------------------------

object PhoneStorageProtocolBounds {
    const val MAX_ENVELOPE_BYTES = 16 * 1024
    const val MAX_PATH_LENGTH = 512
    const val MAX_ENTRIES_PER_CHUNK = 30
    const val MAX_LIST_RESPONSE_PAYLOAD_BYTES = 12 * 1024
    const val MAX_DIRECTORY_CHUNKS = 1024
    const val MAX_DOWNLOAD_PATHS_PER_REQUEST = 128
    const val MAX_RECURSIVE_ITEMS = 256
}

@Serializable
data class PhoneStorageAccessRequestPayload(
    val action: String = "request_access"
)

@Serializable
data class PhoneStorageAccessStatusPayload(
    val granted: Boolean,
    val rootName: String? = null,
    val message: String? = null
)

@Serializable
data class PhoneStorageListRequestPayload(
    val path: String = "",
    val requestId: String? = null
)

@Serializable
data class PhoneStorageListCancelPayload(
    val requestId: String
)

@Serializable
data class PhoneStorageEntryPayload(
    val name: String,
    val path: String,
    val isDirectory: Boolean,
    val sizeBytes: Long = 0L,
    val lastModified: Long = 0L,
    val mimeType: String? = null,
    val canRead: Boolean = true,
    val canWrite: Boolean = false
)

@Serializable
data class PhoneStorageListResponsePayload(
    val path: String,
    val parentPath: String? = null,
    val entries: List<PhoneStorageEntryPayload>,
    val success: Boolean = true,
    val error: String? = null,
    val requestId: String? = null,
    val chunkIndex: Int = 0,
    val totalChunks: Int = 1,
    val errorCode: String? = null
)

@Serializable
data class PhoneStorageDownloadRequestPayload(
    val path: String = "",
    val paths: List<String>? = null,
    val batchId: String? = null
)

@Serializable
data class PhoneStorageDownloadResponsePayload(
    val path: String = "",
    val accepted: Boolean = true,
    val message: String? = null,
    val batchId: String? = null,
    val queuedCount: Int = 0,
    val errorCode: String? = null
)

object PhoneGalleryProtocolBounds {
    const val MAX_PAGE_SIZE = 20
    const val MAX_OFFSET = 1_000_000
    const val MAX_SEARCH_QUERY_LENGTH = 128
    const val MAX_ALBUMS = 40
    const val MAX_LIST_RESPONSE_PAYLOAD_BYTES = 12 * 1024
    const val MAX_THUMBNAIL_BYTES = 8 * 1024
    const val MAX_TRANSFER_ITEMS = 20
}

@Serializable
data class PhoneGalleryAccessRequestPayload(
    val action: String = "check_access"
)

@Serializable
data class PhoneGalleryAccessStatusPayload(
    val granted: Boolean,
    val scope: String = "none",
    val message: String? = null
)

@Serializable
data class PhoneGalleryListRequestPayload(
    val collection: String = "all",
    val albumId: String? = null,
    val searchQuery: String? = null,
    val sortOrder: String = "date_desc",
    val offset: Int = 0,
    val pageSize: Int = PhoneGalleryProtocolBounds.MAX_PAGE_SIZE,
    val requestId: String
)

@Serializable
data class PhoneGalleryMediaPayload(
    val itemId: String,
    val displayName: String,
    val mediaType: String,
    val mimeType: String? = null,
    val sizeBytes: Long,
    val dateTakenMs: Long,
    val durationMs: Long? = null,
    val width: Int = 0,
    val height: Int = 0,
    val albumId: String? = null,
    val albumName: String? = null
)

@Serializable
data class PhoneGalleryListResponsePayload(
    val collection: String,
    val albumId: String? = null,
    val items: List<PhoneGalleryMediaPayload>,
    val success: Boolean = true,
    val error: String? = null,
    val requestId: String,
    val offset: Int,
    val hasMore: Boolean
)

@Serializable
data class PhoneGalleryAlbumsRequestPayload(
    val requestId: String
)

@Serializable
data class PhoneGalleryAlbumPayload(
    val albumId: String,
    val name: String,
    val itemCount: Int,
    val coverItemId: String?,
    val coverMediaType: String?
)

@Serializable
data class PhoneGalleryAlbumsResponsePayload(
    val albums: List<PhoneGalleryAlbumPayload>,
    val success: Boolean = true,
    val error: String? = null,
    val requestId: String
)

@Serializable
data class PhoneGalleryThumbnailRequestPayload(
    val itemId: String,
    val mediaType: String,
    val requestId: String,
    val previewSize: Int = 0,
    val cancel: Boolean = false,
    val videoOffset: Long? = null,
    val videoCount: Int = 0
)

@Serializable
data class PhoneGalleryThumbnailResponsePayload(
    val itemId: String,
    val requestId: String,
    val mimeType: String? = null,
    val width: Int = 0,
    val height: Int = 0,
    val dataBase64: String? = null,
    val error: String? = null,
    val chunkIndex: Int = 0,
    val totalChunks: Int = 1
)

@Serializable
data class PhoneGalleryTransferRequestPayload(
    val itemIds: List<String>,
    val batchId: String,
    val purpose: String
)

@Serializable
data class PhoneGalleryTransferResponsePayload(
    val accepted: Boolean,
    val message: String? = null,
    val batchId: String,
    val queuedCount: Int = 0,
    val errorCode: String? = null
)

@Serializable
data class NotificationReplyPayload(
    val notificationKey: String,
    val replyText: String
)

@Serializable
data class NotificationReplyAckPayload(
    val notificationKey: String,
    val status: String,
    val sequenceNumber: Long,
    val reason: String? = null
)
