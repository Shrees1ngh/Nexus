# Nexus Protocol Specification (v1)

This document defines the versioned JSON protocol shared by future Windows (.NET 11) and Android (Kotlin) Nexus applications. Language-independent test fixtures live in `protocol/fixtures/`.

> **Scope Note (Subphase 3A):** This specification defines the protocol contract and planned discovery/pairing flows. The Phase 2 `prototype/` remains untouched until Subphase 3B+ begins.

---

## 1. Wire Format & JSON Envelope

All messages use UTF-8 JSON with **camelCase** property names (`JsonSerializerDefaults.Web` in .NET; matching `kotlinx.serialization` / `JSONObject` keys in Kotlin).

```json
{
  "v": 1,
  "type": "hello",
  "id": "msg-0001",
  "replyTo": null,
  "timestampUtc": "2026-11-25T15:30:00Z",
  "payload": {}
}
```

| Field | Required | Constraints | Purpose |
| :--- | :--- | :--- | :--- |
| `v` | Yes | Integer `>= 1` | Envelope schema version. |
| `type` | Yes | 1–64 chars | Message type identifier (e.g., `hello`, `welcome`, `error`, `ping`, `pong`, `auth.challenge`, `auth.response`, `pair.request`, `chat.message`). |
| `id` | Yes | 1–64 chars | Sender-generated unique message identifier for correlation and deduplication. |
| `replyTo` | No | 1–64 chars | Correlates a response (`welcome`, `error`, `pong`, `pair.ack`) to the triggering request's `id`. |
| `timestampUtc` | Yes | ISO-8601 UTC | Sender UTC timestamp. |
| `payload` | No | JSON object | Type-specific body. Unknown fields inside `payload` or the envelope MUST be ignored for forward compatibility. |

---

## 2. Protocol Version Negotiation

Both peers advertise `(protocolVersion, minProtocolVersion)` in `hello` and `welcome`:

1. Validate `1 <= minProtocolVersion <= protocolVersion` on both sides.
2. Compute `selectedVersion = min(local.protocolVersion, remote.protocolVersion)`.
3. If `selectedVersion >= local.minProtocolVersion` **and** `selectedVersion >= remote.minProtocolVersion`, the session proceeds using `selectedVersion` (returned in `welcome.payload.selectedVersion`).
4. Otherwise, the receiver replies with `error` (`code: "incompatible_version"`, `retryable: false`) and closes the connection.

---

## 3. Capability Negotiation (`hello` & `welcome`)

`hello` and `welcome` include a `capabilities` array (max 64 entries, each 1–64 chars, e.g., `["chat.v1", "heartbeat.v1"]`).

> **Security Rule:** Advertised capabilities express **feature compatibility only, never authorization**. Every sensitive feature must still pass cryptographic authentication and local per-device user permission/toggles before executing.

---

## 4. Heartbeat (`ping` & `pong`), Connection States & Error Codes

### Heartbeat (`ping` & `pong`)
- Clients send `ping` (`id` required, optional `payload`) after `hello`/`welcome` negotiation completes. In Subphase 3E, `PairedReady` Android sessions send an automatic `ping` every 15 seconds with a 10-second `pong` deadline (correlated via `replyTo`), complementing Windows `IdleTimeout` (60 seconds).
- Servers reply with `pong` echoing `replyTo = ping.id` and `payload` so the client can measure actual round-trip latency (`performance.now()` or monotonic clock).
- Sending `ping` before `hello`/`welcome` completes is an invalid state transition and is rejected with `forbidden`.

### Connection States (`ConnectionState`)
`Disconnected` → `Discovering` → `Connecting` → `PinningVerified` → `Authenticating` → `PairedReady` (or `Reconnecting` / `Revoked` / `Failed`).

### Standardized Error Codes
`incompatible_version`, `invalid_envelope`, `unauthorized`, `forbidden`, `device_revoked`, `rate_limited`, `pairing_expired`, `pairing_rejected`, `unsupported_type`, `payload_too_large`, `internal_error`.

---

## 5. Pairing State Machine & Failure Recovery

Pairing runs only over a **pinned TLS (`https://` / `wss://`)** channel established from an out-of-band QR code:

```text
[Windows Host]                                  [Android Joiner]
  |-- User opens Pair QR (2-min TTL, secret S)      |
  |                                                 |-- Scans QR (gets tlsCertSha256, S, hostDeviceId)
  | <--------- pair.request (deviceId, pubKey, HMAC(S, ...)) ---|
  |-- Validates S, rate limit, prompts user         |
  | ---------- pair.challenge (nonce) ------------> |
  | <--------- pair.commit (sig(nonce)) ----------- |
  |-- Writes Pending -> Trusted in SQLite           |
  | ---------- pair.ack --------------------------> |-- Writes host to EncryptedPrefs/Keystore
```

### Crash, Disconnect, Retry & Rollback Rules
Distributed commits are **not** automatically atomic—a crash or Wi-Fi drop can occur between `pair.commit` and `pair.ack`:
- **Host crash before storing:** `pair.ack` is never sent. Joiner times out, rolls back any temporary state, and can retry within the QR TTL (until `pair.ack` is issued, the host marks the pairing session `InProgress` rather than consumed).
- **Drop after Host stores, before Joiner receives `pair.ack`:** Joiner has not committed yet, while Host has stored Joiner's `deviceId`. On retry with the same `pairingId` within TTL (or on next `auth.challenge` from that `deviceId`), Host recognizes the already-committed `deviceId` + `publicKey` and re-sends `pair.ack` (idempotent commit) or allows normal auth; if the user cancels on Host, Host rolls back the unacknowledged pending entry.
- **Explicit Abort (`pair.abort`):** Either side rejecting or cancelling sends `pair.abort` and immediately discards all unstored pairing state.

---

## 6. mDNS / DNS-SD Discovery Architecture (Subphase 3D)

- **Service Type:** `_nexus._tcp.local.`
- **TXT Records (non-sensitive metadata only):** `v=1`, `id=<deviceId>`, `name=<deviceName>`. Never publish tokens, secrets, or keys in mDNS TXT records. *(Privacy note: `id` and `name` are visible to devices on the local Wi-Fi/LAN while advertising is active.)*
- **IPv4 and Interface Filtering:**
  - `Nexus.Host` defaults to `https://127.0.0.1:5443` (localhost-only, no mDNS advertisement). Explicit `--lan` binds only to active non-virtual private LAN IPv4 interfaces (`10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`), excluding loopback, APIPA (`169.254.0.0/16`), WSL, Hyper-V, VPN, and virtual adapters.
  - Android filters resolved addresses to private LAN IPv4s, rejecting public, loopback, and APIPA addresses.
- **Zero Implicit Trust:** Discovery data and resolved IP addresses are **untrusted** until TLS certificate pinning (`tlsCertSha256`) and cryptographic challenge-response authentication succeed. Stored endpoints are updated only after `auth.ok`.

---

## 7. Planned Android Permissions (By OS / Target SDK)

Nexus requests **only** permissions required for implemented features:

| Feature / Phase | Permission | OS / Target SDK Notes |
| :--- | :--- | :--- |
| Network & TLS (3B/3C) | `INTERNET`, `ACCESS_NETWORK_STATE` | Normal permissions; granted at install. |
| QR Pairing (3C) | `CAMERA` | Runtime permission; requested only when user opens QR scanner. |
| mDNS Discovery (3D) | `CHANGE_WIFI_MULTICAST_STATE` | Needed for `WifiManager.MulticastLock` / `NsdManager` on Wi-Fi. |
| Local Network (Android 17+ / API 37+) | `ACCESS_LOCAL_NETWORK` | Runtime prompt on Android 17+ for LAN peer communication. |
| Background Reconnect (Deferred to Phase 4) | `FOREGROUND_SERVICE`, `FOREGROUND_SERVICE_CONNECTED_DEVICE`, `POST_NOTIFICATIONS` | **Not** requested in Phase 3 minimal test client; added in Phase 4 when persistent background service is introduced. |


## Phase 5A — File Transfer Control Plane & HTTPS Binary Streaming (`file.transfer.v1`)

- **Capabilities:** Both peers advertise `"file.transfer.v1"` in `hello` / `welcome`.
- **Control Plane (Authenticated WSS `/ws`):**
  - `file.offer`: `{ transferId, fileName, fileSizeBytes, mimeType?, sha256Hex? }`
  - `file.accept`: `{ transferId, transferToken?, expiresAtUtc? }` (Windows issues a 32-byte random single-use token bound to `transferId`, `deviceId`, direction, and 5-minute TTL)
  - `file.reject`: `{ transferId, reason? }`
  - `file.progress`: `{ transferId, bytesTransferred, totalBytes, speedBytesPerSec, etaSeconds? }`
  - `file.cancel`: `{ transferId, reason? }`
  - `file.complete`: `{ transferId, bytesTransferred, sha256Hex, verified }`
  - `file.failed`: `{ transferId, code, message }`
- **Binary Data Plane (Pinned HTTPS on Windows Host):**
  - **Android → Windows:** `PUT /api/files/upload/{transferId}` with `X-Nexus-Device-Id` and `X-Nexus-Transfer-Token`. Streams directly to `.nexus-part-{transferId}` with incremental SHA-256 and atomic non-overwriting finalization after verification.
  - **Windows → Android:** `GET /api/files/download/{transferId}` with `X-Nexus-Device-Id` and `X-Nexus-Transfer-Token`. Streams via Android `MediaStore.Downloads` (`IS_PENDING = 1` until SHA-256 matches) or `Downloads/Nexus` on API 26–28.

## Phone Storage Browser (`phone.storage.v1`)

- **Capability & Transport:** Android advertises `phone.storage.v1`. The control messages below use the authenticated WSS session; file contents use the existing peer-authenticated, pinned HTTPS file-transfer pipeline. This works over the existing local Nexus connection without a cloud service or internet access.
- **Message types and payloads** use camelCase JSON:
  - `phone.storage.access.request` *(Windows → Android)*: `{ action: "request_access" }`.
  - `phone.storage.access.status` *(Android → Windows)*: `{ granted, rootName?, message? }`.
  - `phone.storage.list.request` *(Windows → Android)*: `{ path, requestId }`.
  - `phone.storage.list.cancel` *(Windows → Android)*: `{ requestId }`; cancels a superseded listing where possible.
  - `phone.storage.list.response` *(Android → Windows)*: `{ path, parentPath?, entries, success, error?, requestId, chunkIndex, totalChunks }`. Each entry includes `{ name, path, isDirectory, sizeBytes, lastModified, mimeType?, canRead, canWrite }`; multiple bounded chunks share the request ID and path.
  - `phone.storage.download.request` *(Windows → Android)*: `{ path, paths, batchId }`.
  - `phone.storage.download.response` *(Android → Windows)*: `{ path, accepted, message?, batchId, queuedCount }`.
- **Bounds:** Each envelope is at most 16 KiB; paths are at most 512 characters; each listing chunk contains at most 30 entries and 12 KiB of listing payload; listings are capped at 1,024 chunks; one download request selects at most 128 paths, and recursive folder transfers are capped at 256 items. Windows caches up to 32 directory listings per peer for 30 seconds; `phone.storage.list.cancel` supersedes stale in-flight requests.
- **Authorization & Android storage scope:** Capability negotiation is not authorization. Android requires the user to enable the `MANAGE_EXTERNAL_STORAGE` all-files access setting before listing or download requests are served. Paths are confined to shared storage, and symbolic links are rejected. Android continues to protect other apps' private data and restricts locations such as `Android/data` and `Android/obb`; this permission may be restricted by app-store policy.

## Phone Gallery (`phone.gallery.v1`)

- **Capability & transport:** Android advertises `phone.gallery.v1`; control requests and metadata use the authenticated WSS session, while explicitly requested media files use the existing peer-authenticated, pinned HTTPS transfer pipeline.
- **Message types and payloads** use camelCase JSON:
  - `phone.gallery.access.request` / `.access.status`: `{ action }` / `{ granted, scope, message? }`.
  - `phone.gallery.albums.request` / `.albums.response`: `{ requestId }` / `{ albums, success, error?, requestId }`.
  - `phone.gallery.list.request` / `.list.response`: `{ collection, albumId?, searchQuery?, sortOrder, offset, pageSize, requestId }` / `{ collection, albumId?, items, success, error?, requestId, offset, hasMore }`.
  - `phone.gallery.thumbnail.request` carries `itemId`, `mediaType`, `requestId`, optional `previewSize` and `cancel`. Zero or omitted size requests a thumbnail. A positive size requests a bounded photo preview. Cancellation names the original request. A video request includes a nonnegative `videoOffset` and `videoCount` from 1 through 524288. The response uses ordered 8 KiB chunks with MIME type `application/octet-stream`. Older phone versions cannot stream video. Older Android hosts may return only a thumbnail.
  - `phone.gallery.thumbnail.response` includes `itemId`, `requestId`, `mimeType`, `width`, `height`, `dataBase64` or `error`. Preview JPEG chunks include zero-based `chunkIndex` and `totalChunks` (up to 256 × 8 KiB). The receiver checks dimensions from the JPEG.
  - `phone.gallery.transfer.request` carries `itemIds`, `batchId` and purpose `download` or `share`. Android rejects legacy preview transfers. The response includes `accepted`, `batchId`, `queuedCount`, optional `message` and `errorCode`. An `item_unavailable` error triggers a gallery refresh.
- **Bounds:** Pages contain at most 20 media items; album responses contain at most 40 albums; search queries are at most 128 characters; listing payloads are at most 12 KiB; encoded thumbnails are at most 8 KiB; and each transfer request selects at most 20 media items.
- **Android access scope:** Media is queried through MediaStore, not recursive filesystem scanning. Android photo/video permissions are user-granted in the app settings; the reported scope may be partial or denied. Access is limited to media exposed by the granted platform permission.

## PC Storage Browser (`pc.storage.v1`)

- **Capability & Transport:** Android advertises `pc.storage.v1`; Windows advertises the same capability in `welcome`. Requests and listings use the authenticated local WSS session. File bytes use the existing peer-authenticated, pinned HTTPS transfer pipeline, so this feature works without internet or cloud services.
- **Message types and payloads** use camelCase JSON and reuse the phone-storage payload DTOs:
  - `pc.storage.list.request` *(Android → Windows)* carries `{ path, requestId }`. An empty path requests shared folders.
  - `pc.storage.list.response` *(Windows → Android)*: `{ path, parentPath?, entries, success, error?, requestId, chunkIndex, totalChunks }`.
  - `pc.storage.download.request` *(Android → Windows)*: `{ path, paths, batchId }`.
  - `pc.storage.download.response` *(Windows → Android)*: `{ path, accepted, message?, batchId, queuedCount }`.
  - Listing entries use `{ name, path, isDirectory, sizeBytes, lastModified, mimeType?, canRead, canWrite }`; `lastModified` is Unix epoch milliseconds. Directory responses may arrive as bounded chunks sharing `requestId` and `path`.
- **Bounds & authorization:** Paths are at most 512 characters; each listing chunk contains at most 30 entries and 12 KiB of payload; listings are capped at 1,024 chunks; one request selects at most 128 paths, and recursive downloads are capped at 256 items. Windows accepts requests only from authenticated paired sessions that negotiated `pc.storage.v1`; capability advertisement is not authorization.
- **Windows path scope** uses virtual roots such as `Z:\<32 hex digits>` to preserve drive-shaped v1 paths. Physical paths are never accepted. Each device starts with no access. All storage operations are read-only. Roots must be explicitly shared. Removable storage also requires a separate switch.
- Both response types can carry `errorCode` with `storage_disabled` or `permission_denied`. Unsolicited empty list responses with `storage_changed` or `storage_revoked` invalidate Android navigation and selection. Grants trigger a root refresh. Revocation stops pending work without deleting completed downloads.
- **Transfer behavior:** Android pre-approves the unique requested transfer batch for the existing incoming-file pipeline. The existing Transfers UI provides progress, speed, status, cancellation, and large-file streaming; folder downloads retain their relative directory structure.

## Smart Clipboard 0.6.1

- Negotiated peers use the existing authenticated WebSocket for `clipboard.sync` and `clipboard.ack`. `clipboard.sync.v1` requires an explicit, increasing per-session `sequenceNumber`. Peers advertising only `clipboard.v1` can omit the sequence and still undergo sync-ID replay checks.
- The receiver accepts plain text within 12 KiB UTF-8 and a 16 KiB envelope, validates the content hash and the authenticated origin, and limits incoming sync frames to ten per peer in ten seconds. Unsupported MIME types receive `unsupported` when the payload identifies the sync.
- The `applied` flag must agree with the acknowledgement status. An unconfirmed Android background write uses `pending_manual_copy` with reason `clipboard_write_unverified`. A manual copy may send a later `applied` acknowledgement for the same sync ID within the 60-second fallback lifetime.

## Feature 9 — Notification Mirroring (`notifications.v1`)

- **Capability & Envelope Correlation:** Peers advertise `"notifications.v1"` in `hello` / `welcome`. Request-response correlation uses `ProtocolEnvelope.id` and `ProtocolEnvelope.replyTo` (no duplicate payload `requestId`). Every complete serialized UTF-8 `ProtocolEnvelope` MUST fit `<= 16,384` bytes (`15,360` UTF-8 byte safe split budget via `ProtocolEnvelopeSerializer`), combined `post` string fields `<= 12,288` UTF-8 bytes, max `100` managed notifications per device, max `32` keys per `notification.remove` / `dismiss_all` / `dismiss.ack`, and max `25` keys per snapshot `manifest_chunk`.
- **9 Standardized Message Types:**
  - `notification.status` *(Android → Windows)*: Reports `{ status, listenerBound, permissionGranted, mirroringEnabled, paused, hideContent, sequenceNumber, updatedAtUtc }` under strict 5-level precedence: `disabled` > `permission_denied` (`listenerBound == false`) > `paused` > `listener_disconnected` > `connected`. Windows requests snapshots only when `status == "connected"` and both sides are enabled/unpaused.
  - `notification.sync` *(Bidirectional)*: Windows sends `{ action: "request_snapshot" }`; Android streams immutable captured snapshots sequentially (`stage: "begin"` -> `"manifest_chunk"` -> `notification.post (isSnapshot=true)` -> `"end"` or `"abort"`) with `expectedItemCount == totalSnapshotKeys` (`0..100`), valid empty snapshots (`totalManifestChunks == 0`), contiguous chunk indices, and exact manifest/post equality before Windows commits atomically.
  - `notification.post` *(Android → Windows)*: Live or snapshot notification metadata + optional redacted content (`title`/`text`/`subText` null when `hideContent == true`) with canonical identity-bound SHA-256 `contentHash` computed from UTF-8 byte-length-prefixed `notificationKey | packageName | appName | title | text | subText | postedAtUtc | canDismiss`.
  - `notification.remove` *(Android → Windows)*: Reason-grouped batches (`app_blocked`, `cap_evicted`, `marked_read`, `user_dismissed`, `expired`, or deterministic rescan fallback `canceled`).
  - `notification.dismiss` / `notification.dismiss_all` *(Windows → Android)* & `notification.dismiss.ack` *(Android → Windows, `replyTo = requestEnvelope.id`)*: Two-phase dismissal (`accepted` keeps card in `AwaitingRemoval` until `notification.remove`, `not_found` clears immediately, `not_clearable`/`listener_disconnected`/`permission_denied`/`sync_disabled`/`paused`/`failed` retain card as `Failed`).
  - `notification.mark_read` *(Windows → Android)* & `notification.mark_read.ack` *(Android → Windows, `replyTo = requestEnvelope.id`)*: Invokes a safe non-Activity/non-reply `SEMANTIC_ACTION_MARK_AS_READ` `PendingIntent` on Android (or clearable cancel fallback) paired with RAM-only unread message watermarking, acknowledged via `notification.mark_read.ack` and cleared via `notification.remove (reason = "marked_read")`.
- **Sequencing:** One shared strictly increasing Android-to-Windows `sequenceNumber` counter per authenticated `SessionId` covers all `notification.*` control frames from Android (`LastSequence` resets only when `SessionId` changes).

## Feature 10 — Device Information & Battery Status (`device.info.v1`)

- **Capability & Envelope Correlation:** Peers advertise `"device.info.v1"` in `hello` / `welcome`. Explicit Windows manual refresh requests (`device.info.request`) correlate via `ProtocolEnvelope.id` and `ProtocolEnvelope.replyTo` (optional on spontaneous updates). Every serialized UTF-8 `ProtocolEnvelope` MUST fit `<= 16,384` bytes and carry a valid `TimestampUtc` matching strict ISO-8601 UTC (`yyyy-MM-ddTHH:mm:ss(.fffffff)Z`).
- **4 Standardized Message Types:**
  - `device.info.snapshot` *(Android → Windows)*: Full device telemetry state sent immediately on capability-negotiated session activation, after opt-in re-enable, on Windows `device.info.request`, or after Android network/power callbacks when no baseline snapshot has been emitted yet (`sequenceNumber`, `capturedAtUtc`, `deviceName`, `manufacturer`, `model`, `androidVersion`, `sdkInt`, `batteryPresent`, `batteryPercent` `0..100` or `null`, `chargingState`, `powerSource`, `batteryHealth`, `batteryTemperatureCelsius`, `powerSaveMode`, `networkTransport`; device identity is bound strictly to the authenticated WSS session rather than payload fields).
  - `device.info.update` *(Android → Windows)*: Event-driven telemetry update sent on meaningful state changes (coarsened/debounced at `2,000 ms`, thermal jitter hysteresis `>= 0.5 °C`), obeying the same closed-enum validation (`chargingState`, `powerSource`, `batteryHealth`, `networkTransport`).
  - `device.info.status` *(Android → Windows)*: Availability/privacy envelope (`{ sequenceNumber, capturedAtUtc, status: "enabled" | "disabled", reason?: "session_start" | "user_disabled" | "user_enabled" }`). When Android disables telemetry for the active PC, it sends `status: "disabled"` (`reason: "user_disabled"`) and unregisters live receivers; Windows clears held RAM telemetry for that device.
  - `device.info.request` *(Windows → Android)*: Manual refresh control payload (`{ reason: "manual_refresh" | "reconnect" }`), rate-limited on both Windows (`>= 3,000 ms` per-device cooldown) and Android (`>= 3,000 ms` cooldown).
- **Sequencing, Rate Limits & Privacy Constraints:** One monotonic Android-to-Windows `sequenceNumber` per authenticated session covers all `device.info.*` messages (`LastSequence` resets only on authenticated session change; failed WebSocket enqueues never advance the outbound counter). Windows limits `device.info.snapshot` + `device.info.update` + `device.info.status` to `15` frames per `10s` per peer. Hardware- or OEM-dependent fields (`batteryTemperatureCelsius`, `batteryHealth`, `powerSaveMode`, `networkTransport`) allow explicit `null`/`unknown` rather than fabricated estimates, and raw SSID/BSSID, IP lists, IMEI, serial numbers, or hardware MAC addresses are omitted.

## Feature 11 — Media Controls (`media.controls.v1`)

- **Scope & Opt-In:** Peers advertise `"media.controls.v1"` in `hello` / `welcome`. Direction is **Windows → Android only**, global Android media volume stays excluded, and per-host sharing defaults to `false` on both Windows and Android.
- **6 Standardized Message Types:**
  - `media.status` *(Android → Windows)*: `{ sequenceNumber, capturedAtUtc, sharingStatus, permissionGranted, listenerBound, sharingEnabled, sharingPaused, metadataRedacted?, reason? }` obeying strict precedence `disabled` > `permission_denied` > `listener_disconnected` > `sharing_paused` > `enabled` (never conflating sharing pause with player `playbackState: "paused"`).
  - `media.state` *(Android → Windows)*: Up to `8` active `MediaSessionItem` entries (`sessionKey`, `packageName`, `appName`, `playbackState`, `title?`, `artist?`, `album?`, `positionMs?`, `durationMs?`, `playbackSpeed?`, `positionUpdatedAtUtc?`, `artworkHash?`, `supportedCommands?`), dynamically compacted within `15,360` / `16,384` UTF-8 bytes and stripped when `hideMetadata` is enabled.
  - `media.artwork` *(Android → Windows)*: `{ sequenceNumber, capturedAtUtc, sessionKey, artworkHash, mimeType, width, height, dataBase64 }` for `image/jpeg` / `image/png` (`<= 8,192` encoded bytes, `16..256` px, `<= 262,144` decoded RGBA bytes; Android outputs `<= 96x96` px). `artworkHash` is the 64-hex SHA-256 of the exact **encoded wire bytes**, verified on Windows alongside container IHDR/SOF headers before bitmap decoding.
  - `media.command` *(Windows → Android)*: `{ sessionKey, command, positionMs?, deltaMs? }` supporting `play`, `pause`, `toggle_play_pause`, `next`, `previous`, `stop`, `seek_to`, `seek_forward`, `seek_backward` (`select_session` is omitted; multi-session switching is local Windows UI state; `seek_forward`/`seek_backward` require `ACTION_SEEK_TO` and apply optional `deltaMs` `1,000..300,000`, default `10,000`).
  - `media.command_ack` *(Android → Windows, `replyTo = commandEnvelope.id`)*: `{ sequenceNumber, capturedAtUtc, sessionKey, command, status, detail? }` across closed statuses (`executed`, `unsupported`, `session_not_found`, `permission_denied`, `listener_disconnected`, `disabled`, `sharing_paused`, `rate_limited`, `invalid_parameter`, `failed`).
  - `media.request` *(Windows → Android)*: `{ reason, sessionKey?, artworkHash? }` (`manual_refresh`, `reconnect`, `user_enabled`, `artwork_missing`) subject to `3s` refresh cooldown.
- **Sequencing & Safety Limits:** One shared strictly increasing Android-to-Windows `sequenceNumber` covers all `media.*` messages per authenticated session. Windows enforces `30/10s` inbound and `20/5s` outbound limits, `8` concurrent pending commands per peer with `5s` timeout sweeps, destroyed-session artwork rejection (`DestroyedSessionKeys`), and immediate RAM clearing on opt-out, privacy hide, disconnect, or revocation.

## Phone Controls (`device.controls.v1`)

- **Capability & Opt-In:** Peers advertise `"device.controls.v1"` in `hello` / `welcome`. Direction is **Windows → Android**, using strict per-host opt-in defaulting to `false` on both Windows (`DesktopSettings.DeviceControlsDeviceIds`) and Android (`AutoConnectPrefs` `device_controls_<hostId>`). Every complete serialized UTF-8 `ProtocolEnvelope` MUST fit `<= 16,384` bytes.
- **5 Standardized Message Types:**
  - `device.controls.status` *(Android → Windows)*: `{ sequenceNumber, capturedAtUtc, status: "enabled" | "disabled", writeSettingsGranted, dndAccessGranted, reason?: "session_start" | "user_enabled" | "user_disabled" | "permissions_changed" | "state_changed" }`.
  - `device.controls.state` *(Android → Windows)*: `{ sequenceNumber, capturedAtUtc, mediaVolume, mediaVolumeMax, mediaMuted, brightnessPercent?, brightnessAuto?, brightnessWritable, audioRoute, inCallRoutingSupported, dndEnabled, dndAccessGranted, torchSupported, torchAvailable, torchEnabled, ringMode }`. Closed enums enforce `audioRoute` (`speaker`, `bluetooth`, `wired_headset`, `usb_audio`, `earpiece`, `unknown`) and `ringMode` (`normal`, `vibrate`, `silent`, `unknown`).
  - `device.controls.command` *(Windows → Android)*: `{ target, action, intValue?, boolValue?, modeValue? }` across closed targets (`media_volume`, `brightness`, `audio_route`, `dnd`, `torch`, `ring_mode`) and target-matched actions (`set_percent`, `set_bool`, `toggle`, `set_mode`, `cycle_ring`). `audio_route` switches speaker/default only when `inCallRoutingSupported == true` (active Android `MODE_IN_CALL` or `MODE_IN_COMMUNICATION`).
  - `device.controls.command.ack` *(Android → Windows, `replyTo = commandEnvelope.id`)*: `{ sequenceNumber, capturedAtUtc, target, status, detail? }` with closed ack statuses (`executed`, `permission_denied`, `unsupported`, `busy`, `disabled`, `rate_limited`, `invalid_parameter`, `failed`).
  - `device.controls.request` *(Windows → Android)*: `{ reason: "manual_refresh" | "user_enabled" | "reconnect" }` subject to a `2s` per-peer manual refresh cooldown on both Windows and Android.
- **Sequencing & Safety Limits:** One shared strictly increasing Android-to-Windows `sequenceNumber` covers all `device.controls.*` frames per authenticated session (`LastSequence` resets only when `SessionId` changes). Windows enforces `40/10s` inbound and `30/5s` outbound limits, `8` concurrent pending commands per peer with `5s` timeout sweeps, and immediate RAM state cleanup on opt-out, remote disable, disconnect, or revocation.

## Find My Phone (`device.find.v1`)

- **Capability & Direction:** Peers advertise `"device.find.v1"`. Direction is **Windows → Android**, per-host enabled by default (`AutoConnectPrefs` `find_phone_<hostId>`).
- **Messages (`<= 16,384` UTF-8 bytes):**
  - `device.find.command` *(Windows → Android)*: `{ sessionId, action: "ring" | "stop", durationSeconds: 5..120, flashTorch, commandId? }`.
  - `device.find.command.ack` *(Android → Windows, `replyTo`)*: `{ sessionId, commandId?, action, status: "executed" | "already_active" | "disabled" | "unsupported" | "rate_limited" | "invalid_parameter" | "failed", isRinging, detail? }`.
  - `device.find.status` *(Android → Windows)*: `{ sequenceNumber, capturedAtUtc, state: "idle" | "ringing" | "disabled", enabledForHost, remainingSeconds, reason? }`.

## PC Remote Control (`pc.remote.v1`)

- **Capability & Safety Opt-In:** Peers advertise `"pc.remote.v1"`. Direction is **Android → Windows**. Strictly **opt-in defaulting to `false`** per paired phone (`DesktopSettings.PcRemoteDeviceIds`). Arbitrary shell execution and OS system hotkeys (`Win+R`, `Alt+F4`) are explicitly forbidden.
- **Messages (`<= 16,384` UTF-8 bytes):**
  - `pc.remote.status` / `pc.remote.state` *(Windows → Android)*: per-device authorization flag, CoreAudio master `volumePercent`, `isMuted`, `hostName`.
  - `pc.remote.request` *(Android → Windows)*: requests current status and audio state.
  - `pc.remote.command` / `pc.remote.command.ack` *(Android ↔ Windows)*: bounded `pointer_move` (`|dx|,|dy| <= 2000`), `pointer_click` / `pointer_down` / `pointer_up`, `pointer_scroll`, `type_text` (`1..256` Unicode chars), `key_tap` (strict 22-key whitelist), `presentation` (`start_beginning`, `start_current`, `next`, `previous`, `black_screen`, `exit`), `set_volume` (`0..100`), `toggle_mute`, and `lock_pc` (`confirmed == true` required).

## Screen Mirroring (`screen.mirror.v1`)

- **Control & Binary Transport (`/ws/screen`):** Peers advertise `"screen.mirror.v1"`. Control messages (`screen.mirror.start.request`, `screen.mirror.session.accept`, `screen.mirror.session.reject`, `screen.mirror.session.stop`, `screen.mirror.keyframe.request`, `screen.mirror.state`) negotiate a session ID, cryptographically random `token`, and H.264 stream parameters. Android streams `NXSM` (`0x4E58534D`) 44-byte little-endian H.264 Annex B binary packets over pinned WSS `/ws/screen` authenticated via `X-Nexus-Screen-Session` and `X-Nexus-Screen-Token` headers.

## Second Screen / PC Display Cast (`pc.display.v1`)

- **Control & Binary Transport (`/ws/display`):** Peers advertise `"pc.display.v1"`. Control messages (`pc.display.session.request`, `pc.display.session.accept`, `pc.display.session.reject`, `pc.display.session.stop`, `pc.display.state`, `pc.display.input`) enumerate active Windows displays and accept user-mode JPEG display frames over `/ws/display` (`NXDP` `0x4E584450` 32-byte little-endian header). Touch input (`pc.display.input` normalized `0..1` coordinates) is accepted only when PC Remote permission is enabled for that phone.
