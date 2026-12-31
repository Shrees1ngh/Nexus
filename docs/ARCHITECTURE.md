# Nexus Architecture

## Screen mirror input

Both Windows viewers use MirrorSurface to translate pointer events within the fitted video into normalized coordinates. Keyboard input comes from the focused preview. The separate mirror ownership state keeps the global edge-sharing cursor and keyboard hooks out of the input path. The authenticated Cross Control connection carries a session request with the active mirror ID and a fresh nonce. Input begins only after a matching acceptance. An older Android client cannot acknowledge mirror control.

On Android a full-display control grant is scoped to the capture ID and paired connection generation. View-only capture retains the system capture picker. The accessibility service checks the grant, peer, nonce, authorization and unlocked state before dispatch. It maps the captured display inside the encoder frame, rejects padding and uses the existing STOP overlay. The video socket carries no input.

## Bluetooth call audio

The compact Windows call windows share styling and caller identity resources. The active popup binds its Audio panel to the same preferences and transfer command as the Calls tab. The panel starts closed and resets when the popup hides.

In 0.7.0.6 only desktop Answer and Dial request automatic PC routing. The intent expires with the command timeout and is consumed on off-hook. The Windows monitor tracks one call ID on the registered line. A manual device choice or a confirmed local route ends automatic switching. Phone and PC actions target RemoteDevice and LocalDevice respectively.

The coordinator opens WASAPI only after observing a local route, releases it on return to the phone, and invalidates outstanding discovery results on route changes. The mic indicator tracks capture separately from audio health. PC audio requires recent frame writes in both directions. A stall triggers one stream restart per handover, preserving Nexus mute.

For a mono Bluetooth output, the Windows uplink asks WASAPI to convert the laptop microphone to the phone endpoint's mix format at capture time. The renderer takes that format directly. If the capture client rejects conversion, the relay falls back to render-side conversion. The reverse direction retains its previous path. Local diagnostics report session mute, volume, frame counts and a signal-present flag for floating-point mic packets. No audio samples are logged.

An ended or lost Windows call cannot be selected for native answering. For desktop calls only, six missing line checks trigger one automatic ConnectAsync. Handset and headset answers wait for a manual PC request before reconnecting a missing line.

In 0.7.0.3 a desktop Answer action first checks for a unique matching Bluetooth name on the registered phone line and a single incoming call. It rechecks the enabled Android session and ringing state before answering. If native answering is unavailable, the same ringing session can receive the Android command. WASAPI streams use the Communications category and a primed playback buffer. Windows route monitoring continues after the first local sample. A manual retry targets the monitored call. Diagnostics count frames written and flagged silent without recording audio.

Version 0.7.0.7 sends a single automatic PC request to avoid competing with a multipoint headset. RemoteDevice covers both the handset and Android-connected headsets. Windows endpoint and default-device events refresh the chosen devices. Active relay streams reopen when their endpoint IDs change. Explicit preferences survive temporary disconnections. The software mute gate remains in place across device changes.

Android reports the cellular call state over the authenticated connection. The Windows MSIX registers the phone transport and starts routing on off-hook. Audio stays on Bluetooth and local WASAPI streams. When Bluetooth and audio container IDs differ, Nexus accepts a unique hands-free speaker and microphone pair in one container matching the paired name. Both are excluded from local output and input choices. Registration alone cannot confirm streaming.

## Phase 2: Real-Time Communication (Native WebSockets)

Phase 2 preserves the Phase 1 HTTP + JSON endpoints for message submission, initial history, and recovery, and adds an authenticated `/ws` WebSocket endpoint for instant push delivery and real-time connection health monitoring.

### High-Level Flow

```text
+-------------------------+       HTTP + JSON        +-------------------------------+
|  Browser UI (Windows /  | --- POST /api/messages -> |  ASP.NET Core Minimal Server  |
|  Android Phone)         | <-- GET /api/messages --- |  (.NET 11)                    |
|                         |                           |  |-- Startup Token (RAM)      |
|  WebSocket (/ws)        | <== Instant JSON Push === |  |-- Message Store (RAM, 100) |
|  Auth frame + Ping/Pong | <== Heartbeat (RTT) ====> |  |-- WebSocketHub (max 16)    |
+-------------------------+                           +-------------------------------+
```

### Components

1. **ASP.NET Core Server (`prototype/Program.cs`)**
   - Uses `Microsoft.AspNetCore.Builder` Minimal APIs with `UseWebSockets()`.
   - Binds to `http://localhost:5000` by default unless overridden with `--urls`.
   - Generates a **192-bit (24-byte)** cryptographically random access token on every startup using `RandomNumberGenerator` (48-char hex string) and a unique `serverInstanceId` (`Guid`) to detect server restarts.
   - Enforces a **16 KB (`16,384` bytes)** maximum HTTP request body size in Kestrel (`413 Payload Too Large` on overflow).
   - Does **not** configure permissive CORS (`AllowAnyOrigin`).

2. **WebSocket Connection Manager (`prototype/WebSocketHub.cs`)**
   - Enforces an atomic **16-connection limit** (`Interlocked.Increment`) across all connections, including unauthenticated ones.
   - Validates the complete `Origin` header (scheme, host, and port) on upgrade (`403 Forbidden` on mismatch).
   - Authenticates via the first JSON frame (`{ "type": "auth", "token": "..." }`) within a **5-second timeout** (never via URL query strings). Never logs tokens or raw auth frames.
   - Enforces a **4 KB** limit on complete incoming WebSocket messages (including fragmented frames), and rejects binary frames and malformed JSON safely.
   - Uses a bounded per-client `Channel<string>` (capacity 64, `BoundedChannelFullMode.Wait` with non-blocking `TryWrite`) and a dedicated single-writer send loop so slow or disconnected clients never block HTTP `POST /api/messages` or other clients; when `TryWrite` returns `false` on a full queue, the slow client is aborted/closed so it reconnects and recovers missed messages via `?afterId=`.

3. **HTTP & WebSocket Endpoints**

| Method / Protocol | Path | Auth Required | Purpose |
| :--- | :--- | :--- | :--- |
| `GET` | `/` | No | Serves `wwwroot/index.html`. |
| `GET` | `/api/status` | No | Minimal reachability check (`{ "status": "running", "service": "Nexus Prototype" }`). |
| `GET` | `/api/status/details` | Yes (`X-Nexus-Token`) | Server instance ID, uptime, message count, capacity limit, and active WebSocket count. |
| `GET` | `/api/messages` | Yes (`X-Nexus-Token`) | Returns messages (supports `?afterId=<id>` for missed-message recovery and `historyTruncated` detection). |
| `POST` | `/api/messages` | Yes (`X-Nexus-Token`) | Validates/stores a message and broadcasts it to all authenticated WebSocket clients. |
| `WS` | `/ws` | Yes (first JSON frame) | Real-time `message` push and `ping`/`pong` heartbeat. |

### Browser UI (`prototype/wwwroot/index.html`)

- Pure HTML, CSS, and vanilla JavaScript.
- Separates **Server Reachability**, **Authentication State**, and **Live WebSocket State**.
- Measures **WebSocket round-trip latency (RTT)** using `performance.now()` and matched `ping`/`pong` IDs.
- Deduplicates and sorts messages by monotonic `id` (bounded to 100 messages locally), resets state when `serverInstanceId` changes, and warns if `historyTruncated` is true.
- Uses exponential backoff reconnection (1s → 30s cap) and pauses auto-reconnect on `4001` (invalid token).
- Renders all user-provided fields strictly via `textContent`.

### Known Limitations & Roadmap Alignment

- Plain HTTP and `ws://` only (TLS/`wss://` encryption, authenticated device pairing, and SQLite are planned for **Phase 3**).
- Manual IP entry (automatic mDNS device discovery is planned for a future phase).
- Browser-only UI (native Windows WPF and Android Jetpack Compose apps are planned for **Phase 4**).

### Subphase 3B — Encrypted Host (`windows/src/Nexus.Host/`)

- **Transport:** Kestrel configured for **HTTPS and `wss://` only** (`SslProtocols.Tls12 | SslProtocols.Tls13`); any `http://` URL fails closed at startup. Defaults to `https://127.0.0.1:5443`.
- **Certificate Identity & DPAPI (`CertificateManager.cs`):** Generates an ECDSA P-256 server certificate (`Server Authentication` EKU, `DigitalSignature` key usage, non-CA) and persists it atomically outside the repo (`%LocalAppData%\Nexus\host-cert.dpapi`) using Windows DPAPI (`CurrentUser`) and user-only ACLs. Fails closed on corruption, decryption failure, or expiry.
- **Pinned Leaf Validation (`PinnedCertificateValidator.cs`):** Validates exact SHA-256 leaf fingerprint + validity window + ECDSA P-256 server profile; tolerates self-signed chain/hostname mismatches only under explicit exact-pin trust, enabling resilience across changing LAN DHCP IP addresses (unlike CA-based hostname validation).
- **WSS Handler (`SecureWebSocketHandler.cs`):** Integrates `Nexus.Core` `hello`/`welcome` negotiation, enforces an atomic 16-connection cap, 5s hello timeout, 60s idle timeout, 16 KB complete message limit, and blocks protected operations until Subphase 3C authentication is implemented.

### Subphase 3C — Device Identity & Secure QR Pairing (`windows/src/Nexus.Host/` & `android/`)

- **Persistent Identities:** Windows stores a separate ECDSA P-256 `HostIdentityManager` (`host-identity.dpapi` via DPAPI `CurrentUser`), independent of `host-cert.dpapi`. Android generates a non-exportable ECDSA P-256 keypair in Android Keystore (StrongBox with TEE fallback) and encrypts `TrustedHostStore` (`paired_hosts.enc`) with Android Keystore AES-256-GCM (unique 12-byte IVs, atomic writes, backup exclusions).
- **Secure QR Pairing & Auth:** `PairingManager` issues 256-bit single-use secrets with a 2-minute TTL, per-IP 5-attempt rate limiting, non-blocking user approval, and fresh private-key proof for ack recovery. `PairingQrImageManager` generates square PNGs outside the repo and deletes them on pairing, cancel, expiry, or shutdown. Session authentication binds `auth.challenge` to `sessionId`, `serverDeviceId`, `clientDeviceId`, `tlsCertSha256`, and `expiresAtUtc` using canonical UTC timestamp normalization.

### Subphase 3D — Automatic Device Discovery (`_nexus._tcp.local.`)

- **Explicit LAN Hosting (`--lan`):** `Nexus.Host` still defaults to `https://127.0.0.1:5443` (localhost-only, mDNS inactive). Passing `--lan` (optional `--port <n>`) binds Kestrel only to active non-virtual private LAN IPv4 interfaces (`LanAddressFilter`), excluding loopback, APIPA, WSL, Hyper-V, VPN, and virtual adapters.
- **Windows mDNS (`MdnsAdvertiser.cs`):** Uses `Makaretu.Dns.Multicast.New` (`0.38.0`) to advertise `_nexus._tcp.local.` strictly for active bound LAN listener endpoints, exposing only `v=1`, `id`, and `name` TXT records (never secrets or keys), and updates/unadvertises on `NetworkChange.NetworkAddressChanged`.
- **Android Discovery (`NsdDiscoveryManager.kt`):** Uses native `NsdManager` (`registerServiceInfoCallback` on API 34+, serialized `resolveService` fallback + `MulticastLock` on API 26–33) on a dedicated worker thread, with `ConnectivityManager.NetworkCallback` Wi-Fi lifecycle handling. All mDNS metadata is treated as untrusted: stored `tlsCertSha256` and `hostPublicKeySpkiBase64` are never replaced, and changed endpoints are persisted only after `auth.ok` succeeds.

### Subphase 3E — Automatic Connection Management & Network Recovery

- **Android State Machine & Single-Session Ownership (`NexusWebSocketClient.kt` & `ReconnectPolicy.kt`):** Uses an `AtomicLong` generation guard and serialized state lock to prevent duplicate WebSockets, concurrent reconnects, and stale callback races. Applies bounded exponential backoff (`1s..30s`, `±20%` jitter, max 10 attempts) only to transient network errors; stops immediately (`Failed`/`Revoked`) on certificate pin mismatches on stored endpoints, revocation, and permanent auth errors.
- **Heartbeat & Foreground Lifecycle (`MainActivity.kt` & `AutoConnectPrefs.kt`):** Runs a 15-second `ping` / 10-second `pong` heartbeat in `PairedReady`, supports explicit preferred-host foreground auto-connect and persisted manual disconnect suppression, and cleanly disconnects/stops discovery on `ON_STOP` without background services.
- **Windows Supervised LAN Rebinding (`SupervisedLanHost.cs`):** In explicit `--lan` mode, debounces `NetworkChange.NetworkAddressChanged`, invalidates stale endpoint-bound pairing sessions, stops the previous Kestrel instance within a 5s deadline, retries temporary bind failures, and starts `MdnsAdvertiser` only after Kestrel is listening (pausing cleanly if no LAN IPv4 is active, never falling back to `0.0.0.0`).

### Phase 4A — Shared Runtime (`windows/src/Nexus.Runtime/`) & Windows WPF Desktop (`windows/src/Nexus.Desktop/`)

- **Shared Engine (`Nexus.Runtime`):** Houses `NexusHostRuntime` (`INexusHostController`), `RuntimeOwnershipGuard` (user + data-directory scoped named `Mutex`), `CertificateManager`, `HostIdentityManager`, `TrustedDeviceStore`, `PairingManager`, `MdnsAdvertiser`, `SecureWebSocketHandler`, and `SupervisedLanHost` without any WPF/UI dependencies.
- **Desktop application** — Native WPF and MVVM on .NET 11. The app consumes `INexusHostController` in-process, renders pairing codes in memory with `QrBitmapRenderer`, dispatches runtime events to the UI thread, and performs bounded async shutdown. `Themes/NexusTheme.xaml` defines the light palette and shared controls. Page transitions respect the Windows animation preference.
- **CLI Preserved (`Nexus.Host`):** Remains a thin CLI wrapper over `Nexus.Runtime` sharing `RuntimeOwnershipGuard` and preserving `localhost`-only defaults.

### Phase 4B — Native Android Application Redesign (`android/`)

- **Application Ownership (`NexusApplication.kt` & `NexusAppContainer.kt`):** Single application-scoped `NexusAppContainer` (`NexusRuntimeGateway`) owns `AndroidDeviceIdentity`, `TrustedHostStore`, `AutoConnectPrefs`, `NexusWebSocketClient`, `NsdDiscoveryManager`, and bounded sanitized diagnostic logs — independent of Activity recreation, theme changes, and navigation.
- **MVVM & StateFlow (`NexusMainViewModel.kt` & `NexusUiState.kt`):** Projects `SessionSnapshot`, discovered mDNS hosts, `TrustedHostStore` records (read/updated on `Dispatchers.IO`), and preferences into an immutable `StateFlow<NexusUiState>` collected lifecycle-aware via `collectAsStateWithLifecycle()`.
- **Material 3 UI** — Shared light and dark color roles in `ui/theme/` use neutral gray surfaces with blue action controls. The navigation graph uses a bottom bar on phones and a rail from 600 dp, with short transitions and a bounded content width. Home presents the current or saved PC and points incoming offers to Files. Files owns the Android file picker, transfer controls, and a separate history tab. Nearby is accessible from Home. Devices and Settings lead to pairing, device details, and diagnostics.

### Phase 4C — Android Background Connectivity (`android/`)

- **Serialized Ownership (`ConnectionLifecycleCoordinator.kt`):** Separates UI visibility (`isUiVisible` from `NexusApplication` `ActivityLifecycleCallbacks`) from background service ownership (`isBackgroundEnabled`, `isServiceRunning`). Maintains a single `NexusWebSocketClient` and single `NsdDiscoveryManager`, preserving healthy sessions across rotation and foreground/background transitions.
- **Foreground Service (`NexusConnectionService.kt` & `NexusNotificationHelper.kt`):** Non-exported `connectedDevice` foreground service (`START_NOT_STICKY`), started only via explicit user interaction while the UI is visible. Uses a low-importance silent notification channel (`nexus_connection_channel`) with `Open Nexus` and `Disconnect` (`PendingIntent.FLAG_IMMUTABLE`) and never exposes messages, IPs, keys, or pairing secrets on the lock screen.
- **Battery & OS Boundaries:** Pauses mDNS discovery in the background while `PairedReady`, resumes discovery on `Reconnecting`/`Disconnected` for endpoint recovery, avoids permanent wake locks and battery-exemption requests, and respects Doze, Battery Saver, Task Manager Stop, and Force Stop.

### Phase 4D — Windows System Tray, Startup & Packaging (`windows/src/Nexus.Desktop/`, `windows/installer/`)

- **System Tray (`TrayIconService.cs`):** Uses `System.Windows.Forms.NotifyIcon` with `ContextMenuStrip` (`Open Nexus`, `Start/Stop Host`, `Pair New Device`, `Settings`, `Exit Nexus`), double-click restoration, `TaskbarCreated` Explorer-restart recovery, and clean disposal.
- **Lifecycle & Shutdown (`App.xaml.cs`, `MainWindow.xaml.cs`, `ShutdownCoordinator.cs`):** `ShutdownMode.OnExplicitShutdown` supports minimize-to-tray and close-to-tray (with first-time notice). Explicit Exit and Windows `SessionEnding` use `ShutdownCoordinator` to cancel pairing, stop `NexusHostRuntime`, unadvertise mDNS, dispose tray resources, and release single-instance ownership within bounded deadlines without Dispatcher deadlocks.
- **Startup & Single Instance (`WindowsStartupService.cs`, `DesktopSingleInstance.cs`, `DesktopSettingsStore.cs`):** Persists preferences atomically in `%LocalAppData%\Nexus\desktop-settings.json`, registers only verified installed `.exe` paths in `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` (rejecting `dotnet.exe` and dev `bin/Debug`/`bin/Release` paths), and enforces current-user ACL'd single-instance ownership with window-restore signaling.
- **Packaging (`windows/installer/publish-desktop.ps1`, `windows/installer/Nexus.Desktop.iss`):** Self-contained `win-x64` Release publish + per-user Inno Setup 6 installer (`%LocalAppData%\Programs\Nexus`) preserving `%LocalAppData%\Nexus\` on upgrade and uninstall.

### Phase 4E — Seamless Companion Connectivity (`windows/src/Nexus.Runtime/`, `android/`)

- **Hotspot & Event-Driven Discovery:** `NsdDiscoveryManager.kt` detects active local tethering/hotspot IPv4 interfaces (`NetworkInterface`) alongside `TRANSPORT_WIFI`, and pairs `NsdManager` with a rate-limited `UdpDiscoveryListener` (port `5444`) receiving zero-secret `HostAnnouncementBroadcaster` packets from `SupervisedLanHost` (which also rebinds on Windows `PowerModes.Resume`).
- **Authoritative Connection Manager:** `ConnectionLifecycleCoordinator` subscribes to discovered host updates and triggers `attemptPreferredAutoConnect()` when the preferred host appears (even after earlier transient retry exhaustion, while preserving manual-disconnect and terminal-security-failure suppression).
- **Optional BLE & Companion Presence:** `BlePresenceAdvertiser` (WinRT `BluetoothLEAdvertisementPublisher`, 13-byte `NXUS\x01` + 8-byte SHA-256 prefix) and Android `NexusCompanionManager` / `NexusCompanionService` wake LAN discovery when an associated PC appears; TLS pinning and ECDSA authentication remain mandatory. Notification uses Smart Connect-style quiet states (`Nexus` / `<Host> is online` / `Disconnect`).

See [Roadmap](ROADMAP.md) for the full phased plan, [Protocol Specification](PROTOCOL.md) for the Phase 3+ v1 JSON contract, [Threat Model](THREAT_MODEL.md) for the security architecture, and [Reference Projects](REFERENCE_PROJECTS.md) for architectural comparisons.


## Phase 5A — Bidirectional File Transfer Architecture

- **Windows (`windows/src/Nexus.Runtime/Transfers/FileTransferEngine.cs`, `windows/src/Nexus.Desktop/`):**
  - `FileTransferEngine` manages transfer state (`Offered → Accepted → Transferring → Verifying → Completed` plus `Rejected`, `Cancelled`, `Failed`), enforces one active transfer per peer, issues constant-time-verified single-use transfer tokens, disables Kestrel's 30 MB default body cap solely on `/api/files/upload/{transferId}`, streams via `ArrayPool<byte>` (64 KB default buffer) with `IncrementalHash` SHA-256, checks `DriveInfo` free space, sanitizes filenames (`FileNameSanitizer`), and cleans up `.nexus-part-*` files on any failure, cancellation, or device revocation.
  - `Nexus.Desktop` provides the `Files` navigation section (`MainViewModel` + `MainWindow.xaml`), native file/folder pickers, incoming offer acceptance, live progress/speed/ETA, cancellation, and Explorer folder reveal without executing received files.
- **Android (`android/app/src/main/java/com/nexus/android/transfers/FileTransferManager.kt`):**
  - Uses Storage Access Framework (`OpenDocument`) and `ContentResolver` for zero-copy streaming uploads over `PinnedTlsFactory` OkHttp, `StatFs` storage checks, `MediaStore.Downloads` (`IS_PENDING`) for atomic non-overwriting downloads into `Downloads/Nexus`, and `NexusNotificationHelper` completion/offer alerts.

## Phase 5B — File Transfer UI & Queue Management

- **Sequential Batch Queue (`TransferQueueManager.cs` / `FileTransferManager.kt`):**
  - Wraps the single-transfer-per-peer Phase 5A engine with a concurrency-safe sequential queue (`Queued` → `Offered` → `Accepted` → `Transferring` → `Verifying` → `Completed`, plus `Rejected`, `Cancelled`, `Failed`, `Interrupted`).
  - `FileOfferPayload` carries optional `batchId`, `batchIndex`, `batchTotalFiles`, and `batchTotalBytes` so receivers can present batch summaries and offer explicit `Accept All` / `Reject All` actions.
  - Supports individual cancel, `Cancel All`, removing `Queued` items, retrying failed/rejected/cancelled/interrupted items, continuing remaining files after an individual failure, and EMA speed smoothing.
- **Per-Device Opt-In Auto-Accept:**
  - Disabled by default on both platforms (`DesktopSettings.AutoAcceptDeviceIds`, `AutoConnectPrefs.isAutoAcceptEnabledForHost`); storage, authorization, and SHA-256 verification remain enforced when enabled.
- **Persistent Local Transfer History (`TransferHistoryStore.cs` / `TransferHistoryStore.kt`):**
  - Atomically stores up to 200 entries in `%LocalAppData%\Nexus\transfer-history.json` (Windows) and `filesDir/transfer_history.json` (Android) without tokens or file contents. Incomplete entries from a prior process are marked `Interrupted` on startup and never auto-restarted; `Clear` never deletes received files.

## Phase 5C — Native OS Integration (`0.5.4`)

- **Android Share-Sheet & Staging (`ShareActivity.kt`, `ShareStaging.kt`, `ShareTransferService.kt`, `TransferNotifications.kt`):**
  - `ShareActivity` registers for `ACTION_SEND` and `ACTION_SEND_MULTIPLE`, deduplicates repeated/recreated intents, displays a compact confirmation sheet with file sizes, trusted device picker, offline retry/pairing fallback, and dispatches queued transfers via `ShareTransferService`.
  - `ShareStaging` validates content URIs (`EXTRA_STREAM` / `ClipData`), checks `StatFs` space, stages non-persistable external grants into app-private temporary storage, and cleans up staged files on completion, cancellation, or failure.
  - `TransferNotifications` & `NexusNotificationActionReceiver` surface incoming offer Accept/Reject, active Cancel, and completed Open actions.
- **Windows Explorer Integration (`ExplorerShare.cs`, `ShareWindow.xaml`, `DesktopSingleInstance.cs`, `Nexus.Desktop.iss`):**
  - `Nexus.Desktop.exe --share <paths...>` validates untrusted CLI/IPC paths (existence, size, Unicode/long-path support), forwards batches over the same-user single-instance pipe when already running or launches a compact confirmation `ShareWindow` without starting duplicate host instances.
  - `Nexus.Desktop.iss` registers an optional user-controlled `Send with Nexus` shortcut in `%AppData%\Microsoft\Windows\SendTo` (`--share`), cleans it up if deselected or uninstalled, and preserves the scoped `TCP 5443` / `UDP 5353` `LocalSubnet` firewall rules.

## Phase 5F — Phone Storage Browser (`phone.storage.v1`)

- **Android (`PhoneStorageManager.kt`):** Uses Android's all-files access special permission to browse user-accessible shared storage through bounded, read-only filesystem operations. Requested paths are normalized, confined to the shared-storage root, and symbolic links are skipped. Selected files and folders use the existing streamed transfer queue; the former single-folder SAF grant is removed and released.
- **Windows (`PhoneStorageEngine.cs`, `FilesView.xaml`):** The Phone Storage tab requests access status, assembles bounded directory-listing chunks, and correlates download batches to the requested destination. It keeps up to 32 directory listings per peer in memory for 30 seconds, serves fresh back/forward navigation immediately, deduplicates active requests, and asks Android to cancel superseded listings. Explicit refresh bypasses the cache. Existing transfer UI provides streaming progress, cancellation, and transfer status.
- **Offline & platform limits:** Control messages use the authenticated local WSS session and file bytes use the existing pinned HTTPS transfer endpoint. No cloud or internet service is involved. Android still blocks other apps' private data and restricts locations such as `Android/data` and `Android/obb`; all-files access is a user-enabled special setting and may be restricted by app-store policy.

## Phase 5G — PC Storage Browser (`pc.storage.v1`)

- Windows stores per-device policies as DPAPI-protected blobs in the trusted-device SQLite database. Missing or unreadable policies deny access. Pairing and revocation clear existing grants transactionally. Windows Settings → Devices controls read-only shares and removable media.
- The host resolves authenticated session identities to revocable grants. Each folder has a virtual alias and a stored volume, file index and creation time. Windows checks local drive type, opens each path component without following reparse points, verifies its resolved name and holds handles through enumeration or file access. Queue preparation, offers, resume and HTTPS reads use the same grant. Changes invalidate the entire device grant, cancel its remote requests and notify Android. Remote batches are excluded from restart checkpoints and manual retry history paths.
- **Android (`PcStorageBrowserManager.kt`, `NexusWebSocketClient.kt`, `FilesScreen.kt`):** The PC files tab requests and assembles correlated listing chunks, supports drive/folder navigation and multi-selection, and requests downloads using the existing file-transfer pipeline. Requested batches are pre-approved narrowly by batch ID so downloads enter Transfers without weakening the user's general incoming-file preferences.
- **Offline & permissions:** All control and data traffic uses the existing paired local WSS/HTTPS Nexus connection. No internet, cloud service, broad Android storage permission, Windows elevation, file mutation, or remote command execution is introduced. Windows file access remains subject to the current user's ACLs; mapped network drives, alternate data streams, and reparse points are excluded.

## Phase 5H — Phone Gallery (`phone.gallery.v1`)

- **Android (`PhoneGalleryManager.kt`):** Queries user-visible photos and videos through MediaStore, reports granted or partial media access, returns bounded album and paginated listing metadata, and creates cached thumbnails on request. Newest/oldest ordering uses `DATE_TAKEN` with `DATE_MODIFIED` (seconds converted to milliseconds) as the fallback before pagination. Media transfers are queued only after an explicit Windows request and use MediaStore content URIs with the existing verified transfer pipeline.
- Windows requests thumbnails for realized gallery rows and keeps a bounded per-session cache. The five-column maximum, sorting, selection and paging remain independent of the viewer. Android encodes a JPEG with a 1,600-pixel maximum edge for opening and up to 2,560 pixels on zoom. Windows checks chunk order, sizes and JPEG dimensions, then decodes off the UI thread with WPF OnLoad and freezes the result. Navigation, closure and session teardown invalidate outstanding work. This creates no application preview files and does not prevent OS paging or crash dumps. Videos use a seekable stream over the same authenticated session. Windows requests at most 512 KiB per range, retains one range, and displays frames from the native Windows media player. Supported formats depend on installed codecs. Only explicit downloads and sharing use the original-file transfer queue.
- **Privacy & bounds:** Gallery metadata is sent over the authenticated local WSS session; media bytes use the existing pinned HTTPS transfer endpoint. Requests are bounded to 20 items per page/transfer, 40 albums, a 128-character search, 12 KiB listing payloads, and 8 KiB encoded thumbnails. Android access remains limited by user-granted media permissions; no filesystem scan or cloud service is introduced.

## Smart Clipboard

- The Windows clipboard adapter is attached to the WPF window and registers with Win32 only for eligible automatic clipboard operations. It uses native revision and privacy metadata when reading and writing. The shared runtime enforces peer authorization and sequences.
- Android’s application-scoped clipboard coordinator manages platform capabilities, opt-in and focus. It calls the Android provider synchronously for writes, and the secure clipboard manager owns replay tracking and the in-memory fallback.
- Both platforms use their existing authenticated WebSocket for clipboard control frames. See [Smart Clipboard 0.6.1](SMART_CLIPBOARD.md) for status semantics, the platform limits and the reference audit.

## Feature 9 — Notification Mirroring Architecture

- **Windows (`windows/src/Nexus.Runtime/Notifications/NotificationSyncEngine.cs`, `SecureWebSocketHandler.cs`, `Nexus.Desktop/`):**
  - `NotificationSyncEngine` holds mirrored notifications strictly in RAM (never persisted to disk or diagnostic logs) per `(DeviceId, NotificationKey)`, verifies canonical UTC timestamps and identity-bound SHA-256 `contentHash` before advancing per-session `LastSequence`, stages snapshots in `PendingSnapshotBuffer` (fencing paused/aborted/superseded `DiscardedSyncIds`), enforces `24h` TTL and `15m` offline retention grace, and manages two-phase dismiss / mark-as-read state (`PendingAck` `10s` -> `AwaitingRemoval` `8s`, moving to `Failed` on disconnect without silently deleting cards).
  - `Nexus.Desktop` unifies `Alerts` and `Messages` into a single **Messages** hub (`MainViewModel` + `MessageChannelClassifier.cs` + `Views/MessagesView.xaml`) organizing live incoming items into an expandable dynamic channel tree (`Messages -> SMS`, `WhatsApp`, `Telegram`, named chat apps, and `Other alerts`, plus sender/app sub-branches) with **Mark as read**, **Dismiss**, search, and per-device `DesktopSettings` opt-in (`NotificationMirrorDeviceIds`, `ShowDesktopNotificationAlerts`, `HideNotificationContent`) with 1.5s-coalesced single-line tray alerts.
- **Android (`android/app/src/main/java/com/nexus/android/notifications/`):**
  - `NexusNotificationListenerService` bridges `StatusBarNotification` events into `NotificationMirrorManager`'s single serialized executor with callback-free unidirectional `sendLock`, prioritizes `MessagingStyle` (`sender_person`/`EXTRA_HISTORIC_MESSAGES`) and `InboxStyle` ahead of collapsed count summaries, executes native non-Activity `SEMANTIC_ACTION_MARK_AS_READ` intents with RAM-only unread message watermarks, excludes self-package and sibling group summaries, ranks top-100 active notifications by `(postTimeMs DESC, key ASC)` with automatic promotion on removal/unblock, rescans dynamically on allowlist/blocklist changes, supports pre-send redaction, and runs bounded `requestRebind` recovery (`1s..16s`, max 5 attempts) refreshed on `ON_RESUME`.

## Windows Design System & Application Shell

- **Graphite & Citron Design System (`windows/src/Nexus.Desktop/Themes/`):**
  - `DesignTokens.xaml`: bundled `Figtree` typography (SIL OFL 1.1) scale, spacing tokens (`4`, `8`, `12`, `16`, `24`, `32`), and corner radii (`6`, `10`, `14`, `18`).
  - `DarkTheme.xaml` (primary: `#141617` / `#232729` / `#303637` / `#D5DA95` / `#F0F1E9` / `#A5AEAE` / `#3A4344`), `LightTheme.xaml`, and `HighContrastTheme.xaml` consumed via `DynamicResource` for zero-restart runtime switching.
  - `DoodleBackgroundCanvas`: 64+ motif vector wallpaper using a frozen cached base tile and cursor-reactive icon-only Citron highlights, with animation updates capped at 30 FPS.
- **Theme Infrastructure (`ThemeManager.cs` + `DesktopSettingsStore.cs`):**
  - Persists `AppThemePreference` (`Dark` default, `Light`, `System`), `BackgroundPatternEnabled`, `InteractiveDoodleIllumination`, and `ReducedMotion`, without interrupting host or transfer lifecycles.
- **8-Destination Rail Shell (`MainWindow.xaml` + Modular `Views/*` + `FeatureCapabilityRegistry.cs`):**
  - Compact vertical navigation rail (`Home`, `Messages`, `Calls`, `Files`, `Clipboard`, `Tools`, `Workspace`, `Settings`), bottom device selector (hiding revoked devices), capability-driven availability states, a 7-category `SettingsView` with live search, and a dedicated `TroubleshootingWindow` dialog for connection checks, sanitized diagnostic reports, and advanced host/TLS details. Standalone Device Chat is retired from consumer UI.

## Device Information & Battery Telemetry (Feature 10)

- **Android (`android/app/src/main/java/com/nexus/android/deviceinfo/`):**
  - `AndroidDeviceInfoProvider` reads standard Android SDK APIs (`Build.MANUFACTURER`, `Build.MODEL`, `Build.VERSION.RELEASE`, `Build.VERSION.SDK_INT`, sticky `Intent.ACTION_BATTERY_CHANGED`, `PowerManager.isPowerSaveMode`, and `ConnectivityManager` coarse `NetworkCapabilities` transport using existing `ACCESS_NETWORK_STATE`, requesting zero new permissions).
  - `AndroidDeviceTelemetryObservation` registers dynamic battery, power-save, and `NetworkCallback` listeners only while an authenticated, capability-negotiated (`device.info.v1`), opted-in host session is active (no background polling loop).
  - `DeviceInfoReporter` serializes state transitions onto a single background executor, debounces live updates (`2,000 ms`), applies thermal hysteresis (`>= 0.5 °C`), enforces `3,000 ms` manual refresh cooldowns, stores per-host opt-out synchronously in `AutoConnectPrefs` (`device_telemetry_<hostId>`), and clears host preferences on `removeTrustedHost`.
- **Windows (`windows/src/Nexus.Runtime/Telemetry/DeviceTelemetryEngine.cs` & `Nexus.Desktop/`):**
  - `DeviceTelemetryEngine` holds received telemetry in RAM isolated by authenticated peer `DeviceId` (zero plaintext telemetry logs or persistent disk history), checks authenticated `SessionId` and monotonic `sequenceNumber`, enforces a `15 / 10s` sliding-window burst limit and `3s` refresh cooldown, preserves `"Offline · Last known ..."` summaries across temporary disconnects, and wipes state immediately on `DeviceRevoked`, `user_opt_out`, or host shutdown.
  - `DesktopSettingsStore` stores per-device Windows opt-out IDs in additive `DisabledDeviceTelemetryIds` (keeping `SettingsVersion = 3`), synced on startup and toggled live from Settings. `MainViewModel` projects live device identity, battery, charging, power-save, coarse network transport, and Refresh actions onto `HomeView` hero badges (with `CompactLiquidBatteryIndicator` rendering smooth percentage-driven Green/Amber/Red liquid fill, gentle capped wave motion respecting `ReducedMotion`, charging bolt, and muted offline state), `WorkspaceView` Device Health cards, and Android `DeviceDetailsScreen`.

## Media Controls (`media.controls.v1`, Feature 11)

- **Android (`android/app/src/main/java/com/nexus/android/media/` & `NexusNotificationListenerService.kt`):**
  - `AndroidMediaSessionGateway` uses platform `MediaSessionManager` (API 21+) behind existing `NotificationListenerService` trust (`NexusNotificationListenerService.attachMediaObserver` with `mediaObserverLock` late-attach replay and duplicate suppression), inspects live `playbackState`/`actions` before `toggle_play_pause` (`play()`/`pause()`) and relative `ACTION_SEEK_TO` seeks, and downscales local artwork URIs/bitmaps (`<= 96x96`, `<= 8,192` encoded JPEG/PNG bytes) hashed over encoded bytes.
  - `MediaControlsManager` owns a serialized single-thread `ScheduledExecutorService`, unidirectional `sendLock`, monotonic `sessionKey` allocation, `150 ms` coalescing, `media.state`-before-`media.artwork` ordering, per-host `AutoConnectPrefs` opt-in (`media_controls_<hostId>`, default `false`) plus independent pause (`isMediaSharingPaused`) and privacy redaction (`isMediaHideMetadata`), and clean `shutdown()`/`removeTrustedHost` teardown.
- **Windows (`windows/src/Nexus.Runtime/Media/MediaControlsEngine.cs` & `Nexus.Desktop/`):**
  - `MediaControlsEngine` isolates ephemeral RAM-only state by authenticated `(DeviceId, SessionId)`, enforces per-device Windows opt-in (`DesktopSettings.MediaControlDeviceIds`, default `false`), separates `IsMediaDisplayPausedLocally` from Android `sharing_paused` and player `paused`, immediately wipes cached artwork and track metadata on `HideMediaMetadata`, stages pre-state artwork safely while rejecting destroyed sessions (`DestroyedSessionKeys`), and tracks up to `8` pending commands per peer with `5s` timeout sweeps and replay/cross-session ack rejection.
  - `MainViewModel` + `HomeView.xaml` + `SettingsView.xaml` expose local multi-session selection, manual **Refresh**, `TryDecodeVerifiedArtwork` (verifying encoded SHA-256 and PNG/JPEG headers before WPF bitmap decoding), a presentation-only 1s progress timer gated to `(Home selected && window visible && playing && duration > 0 && !ReducedMotion)`, and explicit quick opt-in.

## Phone Controls (`device.controls.v1`)

- **Android (`android/app/src/main/java/com/nexus/android/controls/` & UI):**
  - `AndroidDeviceControlsGateway` observes official public OS APIs (`AudioManager.STREAM_MUSIC`, `Settings.System` brightness + `canWrite`, `AudioManager` active output device & in-call `setCommunicationDevice`/`clearCommunicationDevice`, `NotificationManager` DND + `isNotificationPolicyAccessGranted`, `CameraManager.TorchCallback` & `setTorchMode`, and `AudioManager.ringerMode`) using non-exported broadcast receivers, `ContentObserver`, `AudioDeviceCallback`, `OnModeChangedListener` (API 31+), and `TorchCallback`.
  - `DeviceControlsManager` serializes all state onto a dedicated `ScheduledExecutorService` with `120 ms` OS change coalescing, `2,000 ms` manual refresh cooldown, unidirectional `sendLock` over session-scoped monotonic `sequenceNumber`, per-host opt-in (`AutoConnectPrefs` `device_controls_<hostId>`, default `false`), permission/state status pushes, `ON_RESUME` permission refresh (`MainActivity`, `SettingsScreen`), and `removeTrustedHost` cleanup.
- **Windows (`windows/src/Nexus.Runtime/Controls/DeviceControlsEngine.cs` & `Nexus.Desktop/`):**
  - `DeviceControlsEngine` tracks ephemeral RAM-only phone control snapshots per authenticated `(DeviceId, SessionId)`, enforces `40/10s` inbound and `30/5s` outbound rate limits, `8` concurrent pending commands with `5s` timeout sweeps and `replyTo` correlation, and wipes state on disable, disconnect, or revocation.
  - `MainViewModel` + `HomeView.xaml` + `SettingsView.xaml` (`DesktopSettings.DeviceControlsDeviceIds`, default `false`) bind the live Home Phone controls card (debounced `120 ms` Media volume & Display brightness sliders with drag tracking & `600 ms` echo suppression, Audio routing status/in-call toggle, DND, Torch, Ring mode cycle, Refresh, and honest permission/call-only footers).

## Quick Actions, Find Phone, PC Remote, Screen Mirroring & Second Screen

- **Find My Phone (`device.find.v1`):** `FindPhoneManager` (Android) + `FindPhoneEngine` (Windows) trigger `USAGE_ALARM` `MediaPlayer` + `VibrationEffect` + optional rear torch flash, ongoing **Stop ringing** notification via `NexusNotificationActionReceiver`, bounded 5–120s auto-stop, `1.5s` rate limit, and live Windows Stop button.
- **PC Remote (`pc.remote.v1`):** `PcRemoteEngine` + `WindowsPcInputExecutor` (x64 `NativeInput` 40-byte `SendInput`, CoreAudio `IMMDeviceEnumerator`/`IAudioEndpointVolume`, `LockWorkStation`) controlled by Android `PcRemoteController` + `PcRemoteScreen` (Trackpad, Keyboard, Presentation, Volume/Media, confirmed Lock PC), gated off by default in `DesktopSettings.PcRemoteDeviceIds`.
- **Screen Mirroring (`screen.mirror.v1`):** Android `ScreenMirrorConsentActivity` + `ScreenMirrorService` (`FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION` before `getMediaProjection`, `MediaProjection.Callback` before `createVirtualDisplay`, 16-px aligned `H264SurfaceEncoder`) streams `/ws/screen` `NXSM` frames to Windows `ScreenMirrorService` (`MfH264Decoder` + `Nv12Transform`) and `ScreenMirrorView.xaml` + Fullscreen viewer.
- **Second Screen / PC Display Cast (`pc.display.v1`):** Windows `PcDisplayCastService` enumerates monitors natively via `EnumDisplayMonitors`, captures via GDI `StretchBlt` + change-hash idle skip + WinRT `BitmapEncoder` JPEG encoding over `/ws/display` `NXDP`, and renders on Android `PcDisplayViewerScreen` with optional normalized touch injection when `PcRemote` permission is active (honestly documenting `IddCx` requirements for extended blank virtual displays).
