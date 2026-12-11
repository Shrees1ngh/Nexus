# Nexus Development Log

## 2026-11-25 — Phase 1 Initialization & Prototype Implementation

### Environment Verified
- OS: Windows (`10.0.26300`)
- .NET SDK: `11.0.100` (`.NET 11.0.0` runtime)
- Git: `2.50.1.windows.1`
- Repository: `c:\Projects\Nexus` (`main` branch, clean)

### Architectural Decisions
- **ASP.NET Core Minimal API (`net11.0`):** Chosen to keep the Phase 1 server simple, dependency-free, and easy to understand.
- **Default `localhost` binding:** Prevents accidental LAN exposure. Trusted LAN testing uses the specific Wi-Fi IPv4 address via `--urls`.
- **Two-tier status endpoints:** `/api/status` exposes only minimal reachability (`running`) without auth, while `/api/status/details` and `/api/messages` require `X-Nexus-Token`.
- **Safe DOM rendering:** UI uses `document.createElement` and `.textContent` exclusively for user-supplied strings to prevent XSS.
- **In-memory limits:** Max 100 messages (FIFO eviction), max 50 chars for sender name, max 2,000 chars for message text.

### Test Results

| Test Case | Result | Notes |
| :--- | :--- | :--- |
| Build (`dotnet build`) | **Passed** | `0 Warning(s)`, `0 Error(s)` on `.NET 11.0.100`. |
| Server startup & default binding | **Passed** | Bound to `http://localhost:5000`; generated random 48-char hex token in console. |
| Minimal unauthenticated `/api/status` | **Passed** | Returned `{ status: "running", service: "Nexus Prototype" }` only. |
| Invalid / missing auth (`401`) | **Passed** | `/api/status/details`, `GET /api/messages`, `POST /api/messages` all returned `401 Unauthorized`. |
| Valid auth (`/api/status/details`) | **Passed** | Returned uptime, `messageCount`, and `maxMessages = 100`. |
| Empty & oversized input rejection (`400`) | **Passed** | Rejected empty sender, 51-char sender, whitespace-only text, and 2,001-char text with `400 Bad Request`. |
| Sending & receiving messages | **Passed** | `POST /api/messages` and `GET /api/messages` stored and returned messages accurately. |
| Safe rendering of HTML-like content | **Passed** | `<script>alert('xss')</script><img src=x onerror=alert(1)>` preserved as plain text; `index.html` uses `textContent` (`innerHTML` not present). |
| Message storage limit (100 max) | **Passed** | After 105 messages, `messageCount` remained `100` with `id` `6..105` retained. |
| Connection failure handling | **Passed** | Stopping the server produced connection refusal as expected; UI handles unreachable/401 states gracefully. |
| Physical Android-to-Windows LAN test | **Passed** | Verified by user on local Wi-Fi: bidirectional message exchange succeeded; noticeable delay (~2.5s) observed due to HTTP polling, confirming the need for WebSockets in Phase 2. |

### Targeted Corrections & Additional Tests (2026-11-25)
- **Frontend race condition & polling:** Added monotonic `authEpoch`, `AbortController`, `pollInFlight` guard, `setTimeout`-based sequential polling, and `4000ms` request timeouts in `prototype/wwwroot/index.html`. Verified in Node.js VM that overlapping polls are prevented and stale in-flight responses after Disconnect do not restore authenticated state.
- **Request body size limit:** Configured Kestrel `MaxRequestBodySize = 16384` bytes (16 KB) in `prototype/Program.cs` with explicit `413 Payload Too Large` JSON error handling.
- **Documentation & smoke test:** Corrected `docs/ARCHITECTURE.md` to document the 192-bit (24-byte) access token, aligned roadmap summaries across `README.md`, `docs/ARCHITECTURE.md`, and `docs/ROADMAP.md`, and added `prototype/smoke-test.ps1`.
- **Smoke test (`prototype/smoke-test.ps1`):** **Passed** — verified build, minimal `/api/status`, `401` rejections, `400` input validation, `413` body limit, HTML-like text preservation, 100-message cap, and server restart (old token rejected with `401`, new token accepted, RAM store cleared).

## 2026-11-25 — Phase 2 Real-Time Communication (Native WebSockets)

### Architectural & Security Decisions
- **Modular WebSocket Hub (`prototype/WebSocketHub.cs`):** Separated WebSocket connection management from `Program.cs`. Enforces an atomic 16-connection cap (`Interlocked.Increment`), complete `Origin` validation (scheme, host, port), 5-second authentication timeout, 4 KB incoming message limit (including fragments), and a bounded per-client `Channel<string>` (capacity 64, `DropOldest`) with a single-writer send loop.
- **Session & Sync (`prototype/Program.cs`):** Added `serverInstanceId` (`Guid`), `?afterId=` filtering on `GET /api/messages`, and `historyTruncated` detection when missed messages were evicted past the 100-message cap.
- **Browser UI (`prototype/wwwroot/index.html`):** Replaced continuous HTTP polling with `/ws` real-time push, `performance.now()` matched `ping`/`pong` WebSocket RTT measurement, exponential backoff reconnection (1s → 30s), ID-sorted bounded deduplication, and `authEpoch` protection.

### Test Results
- **PowerShell Smoke Test (`prototype/smoke-test.ps1`):** **Passed** (`ALL PHASE 1 & PHASE 2 SMOKE TESTS PASSED.`) — verified all Phase 1 HTTP checks plus mismatched `Origin` rejection, 5s auth timeout (`4001`), invalid token (`4001`), multi-client auth & broadcast, fragmented `ping`/`pong`, malformed JSON & unsupported type error handling, aborted client isolation (`5ms`), >4 KB fragmented frame rejection (`1009`), binary frame rejection (`1003`), atomic 16-connection limit, concurrent submission ordering & `?afterId=` recovery, `historyTruncated=true` detection, and server restart `serverInstanceId` reset.
- **Frontend WebSocket VM Tests (Node.js `v24.5.0`):** **Passed** — verified duplicate prevention and ID ordering during history sync, continuous HTTP polling disabled during active WebSocket, matched `ping`/`pong` RTT readout, `serverInstanceId` reset and `historyTruncated` warning, manual disconnect & stale callback protection, and exponential backoff reconnect on unexpected drop.
- **Physical Android-to-Windows LAN Test:** **Passed** (2026-11-25) — Verified by user on local Wi-Fi after the JSON casing fix; real-time bidirectional messages appear immediately without manually reconnecting.

### WebSocket JSON Contract & Reliability Fixes (2026-11-25)
- **Root cause fixed:** `WebSocketHub.cs` now uses a shared `JsonSerializerOptions(JsonSerializerDefaults.Web)` so all WebSocket frames (`auth_ok`, `message`, `pong`, `error`) match the HTTP API's camelCase JSON contract (`id`, `sender`, `text`, `timestampUtc`).
- **Ordering, overflow, and cursor hardening:** `wsHub.BroadcastMessage(created)` now enqueues inside `storeLock` (strict ID order); `WebSocketClient` uses `BoundedChannelFullMode.Wait` with non-blocking `TryWrite` (so a full 64-item channel returns `false`) and closes overflowing slow clients via `MarkOverflowAndClose()` so they reconnect and recover via `?afterId=`; `index.html` advances `lastSyncedId` contiguously (`advanceContiguousCursor()`) and triggers gap sync if an out-of-order ID arrives.
- **Verification:** Re-ran `prototype/smoke-test.ps1` (including case-sensitive camelCase payload checks on HTTP + WS and a deterministic `BlockingWebSocket` queue saturation test) and a real-server two-browser Node.js E2E test confirming instant bidirectional rendering without manual reconnection. **All automated checks passed.**

## 2026-11-25 — Subphase 3A: Protocol & Security Architecture
- **Reference Study (`docs/REFERENCE_PROJECTS.md`):** Inspected `nectarlink` and `TwinDesk`; adopted `(protocolVersion, minProtocolVersion)` negotiation, explicit pairing commit/retry/rollback rules, per-IP anti-lockout rate limiting, and LAN IP validation for future mDNS.
- **Shared Core (`src/Nexus.Core/`):** Implemented `ProtocolEnvelope`, `ProtocolJson` (`JsonSerializerDefaults.Web`), `MessageTypes`, `ProtocolErrorCodes`, `ConnectionState`, `HelloPayload`, `WelcomePayload`, `ErrorPayload`, `AuthChallengePayload`, `ProtocolNegotiator`, and `ProtocolValidator` with zero external dependencies.
- **Specifications & Fixtures:** Created `docs/PROTOCOL.md`, `docs/THREAT_MODEL.md`, and 6 language-independent JSON fixtures in `protocol/fixtures/`.
- **Tests:** `tests/Nexus.Core.Tests` passed all 7 protocol & fixture tests (`ALL 7 NEXUS.CORE PROTOCOL TESTS PASSED.`). Phase 1 & Phase 2 prototype preserved untouched.

## 2026-11-25 — Subphase 3B: Encrypted Communication (TLS + WSS)
- **Dependency Verified:** `System.Security.Cryptography.ProtectedData` `11.0.0` (MIT, .NET 11 compatible) pinned in `src/Nexus.Host/Nexus.Host.csproj`.
- **Certificate & Pinning:** Implemented `CertificateManager.cs` (ECDSA P-256, ServerAuth EKU, DPAPI CurrentUser, user-only ACL, atomic persistence, cross-process Mutex, fail-closed on corruption/expiry) and `PinnedCertificateValidator.cs` in `Nexus.Core`.
- **Encrypted Host (`src/Nexus.Host/`):** Implemented HTTPS/`wss://`-only Kestrel host (`https://127.0.0.1:5443` default, rejects `http://` URLs) and `SecureWebSocketHandler.cs` (`hello`/`welcome`, `ping`/`pong`, 16-conn limit, 5s hello timeout, 60s idle timeout, 16 KB frame limit, pre-auth `chat.message` blocked).
- **Tests:** `tests/Nexus.TlsClient.Tests` passed all 15 TLS/WSS tests; `tests/Nexus.Core.Tests` passed all 7 protocol tests; `prototype/smoke-test.ps1` passed all Phase 1 & Phase 2 checks.

## 2026-11-27 — Subphase 3C: Device Identity, Secure QR Pairing & Android Client
- **Persistent Identities & Storage:** Added `DeviceIdentity.cs` (SPKI + RFC 3279 DER), `HostIdentityManager.cs` (`host-identity.dpapi` independent of TLS cert), `TrustedDeviceStore.cs` (`Microsoft.Data.Sqlite 11.0.0`, WAL + `secure_delete`), `AndroidDeviceIdentity.kt` (Android Keystore ECDSA P-256 with StrongBox-to-TEE fallback), and `TrustedHostStore.kt` (Android Keystore AES-256-GCM with unique 12-byte IVs, atomic writes, backup exclusions).
- **Secure QR Pairing & Session Auth:** Added `PairingManager.cs` (256-bit secret, 2-min TTL, per-IP 5-attempt cooldown, non-blocking approval, fresh private-key proof for ack recovery), `PairingQrImageManager.cs` (`QRCoder 1.9.0` PNG opened in Windows viewer with auto-cleanup), `QrScannerScreen.kt` (CameraX + ML Kit), and session-bound `auth.challenge`/`auth.response` with canonical UTC timestamp normalization.
- **Physical Verification (User-Reported):** Physically verified on Windows and Motorola Android — QR pairing, TLS certificate pinning, phone-to-host messaging, trusted reconnect without QR, Android app restart, and Windows host restart all passed. *(Note: An earlier live ECDSA `auth.response` error was observed during initial testing; timestamp normalization and error-state handling were added, though the exact cause of the earlier error was not conclusively established.)*

## 2026-11-28 — Subphase 3D: Automatic Device Discovery (`_nexus._tcp.local.`)
- **Windows LAN & mDNS (`Nexus.Core` + `Nexus.Host`):** Added `LanAddressFilter.cs` (private RFC 1918 IPv4 filtering, virtual/WSL/Hyper-V/VPN exclusion, active listener intersection), explicit `--lan` (and `--port`) mode in `Program.cs` keeping `127.0.0.1:5443` as default, and `MdnsAdvertiser.cs` (`Makaretu.Dns.Multicast.New 0.38.0`, zero vulnerabilities in `dotnet list package --vulnerable --include-transitive`).
- **Android NSD & Endpoint Recovery (`android/`):** Added `CHANGE_WIFI_MULTICAST_STATE` to `AndroidManifest.xml`, `DiscoveredHostRegistry.kt`, `NsdDiscoveryManager.kt` (`registerServiceInfoCallback` on API 34+, serialized `resolveService` + `MulticastLock` fallback on API 26–33, `ConnectivityManager.NetworkCallback` Wi-Fi lifecycle), bounded fallback endpoint dialing in `NexusWebSocketClient.kt` (updating stored endpoints only after `auth.ok`), and UI distinction between discovered, saved-paired, and authenticated hosts in `MainActivity.kt`.
- **Status:** Automated tests pending final run; physical Windows-to-Android discovery testing pending user verification.

## 2026-11-28 — Subphase 3D Physical Verification & Subphase 3E Implementation
- **Subphase 3D Physical Verification (User-Reported):** Passed on Windows and Android for automatic mDNS discovery, trusted host identification, TLS pinning, ECDSA authentication, messaging, and host restart. *(Changed-subnet recovery and discovery-disabled fallback were not separately reported as physically verified.)*
- **Subphase 3E — Connection Management & Recovery:**
  - **Android (`NexusWebSocketClient.kt`, `ReconnectPolicy.kt`, `AutoConnectPrefs.kt`, `NsdDiscoveryManager.kt`, `MainActivity.kt`):** Added generation-guarded single-session ownership, bounded exponential backoff with jitter (`1s..30s`, max 10 attempts), `FailureClassifier` (no retry on stored-pin mismatch, revocation, or permanent auth failure; safe fallback when an untrusted discovered endpoint fails pin), 15s/10s `ping`/`pong` heartbeat, persisted preferred-host auto-connect & manual disconnect suppression, foreground-only lifecycle (`ON_START`/`ON_STOP`), Wi-Fi/link-property recovery without requiring internet, and `Nexus 3E Test Client` heading.
  - **Windows (`SupervisedLanHost.cs`, `LanAddressFilter.cs`, `Program.cs`):** Added serialized supervised Kestrel rebind coordinator for explicit `--lan` mode (debounced network changes, 5s shutdown deadline, stale pairing invalidation on IP change, bounded bind-failure retry, mDNS started only after listener is active, no `0.0.0.0` fallback).
  - **Status:** Automated tests run below; physical Phase 3E verification pending user testing.

## 2026-11-28 — Subphase 3E Physical Verification & Subphase 3F Security Remediation
- **Subphase 3E Physical Verification (User-Reported):** All 7 physical tests passed (preferred-host auto-connect, manual disconnect persistence, Windows host restart recovery, Android network recovery, Windows LAN IP change recovery, foreground lifecycle recovery, heartbeat stability).
- **Subphase 3F Remediation & Security Review (`docs/SECURITY-REVIEW.md`):**
  - Remediated `F-01` through `F-11`: per-rebind `CancellationTokenSource` in `SupervisedLanHost.cs`, `_authRevokeLock` + `device_revoked` machine-readable error code + persisted `revokedAtUtc` in `TrustedHostStore.kt`, `SessionState.Committing` atomic commit ownership in `PairingManager.cs`, `±5 min` auth clock-skew check & per-IP failed-auth rate limiting in `SecureWebSocketHandler.cs`, cross-process `Mutex` in `HostIdentityManager.cs`, fail-closed `TrustedHostStore.kt` without `getOrDefault(emptyList())`, `discoveryGeneration` guard in `NsdDiscoveryManager.kt`, reserved stored-endpoint slot in `buildBoundedCandidates`, and `Nexus 3F Test Client` heading in `MainActivity.kt`.
  - **Status:** Automated tests run below; physical Subphase 3F verification pending user testing.

## 2026-11-28 — Subphase 3F Physical Verification & Phase 4A: Native Windows Desktop (`Nexus.Desktop`)
- **Subphase 3F Physical Verification (User-Reported):** Passed on Windows and Android.
- **Phase 4A Implementation:**
  - **Shared Runtime (`src/Nexus.Runtime/`):** Extracted `CertificateManager`, `HostIdentityManager`, `TrustedDeviceStore`, `PairingManager`, `PairingQrImageManager`, `MdnsAdvertiser`, `SecureWebSocketHandler`, and `SupervisedLanHost`; added `RuntimeOwnershipGuard`, `INexusHostController`, `NexusHostRuntime`, `SendChatMessageToDevice`, and `SendPingToDevice`.
  - **Android Ping Responder (`NexusWebSocketClient.kt`):** Added backward-compatible `MessageTypes.PING` -> `PONG` reply in `PairedReady` for desktop-initiated RTT diagnostics.
  - **WPF Desktop (`src/Nexus.Desktop/`):** Built Windows 11-inspired dark-themed MVVM desktop app (`Overview`, `My Devices`, `File Transfer (Soon)`, `Clipboard (Soon)`, `Notifications (Soon)`, `Settings`), in-memory QR pairing with 2-min countdown & modal approval dialog, device revocation confirmation, bidirectional `chat.message`, `ping` RTT, and bounded sanitized diagnostics.
  - **Status:** Automated `Nexus.Desktop.Tests` and full Phase 1–3F regression suites run below; physical Phase 4A desktop–Android verification pending user testing.

## 2026-11-28 — Phase 4A Physical Verification & Phase 4B: Native Android Redesign
- **Phase 4A Physical Verification (User-Reported):** Passed 9 physical tests (Windows desktop launch, automatic authentication, bidirectional messaging, desktop-initiated ping, QR generation/cancellation, host shutdown, and application restart). *(Dedicated physical fresh QR pairing approval, revocation, and cross-process `RuntimeOwnershipGuard` conflict checks were not physically tested.)*
- **Phase 4B Implementation & Stabilization:**
  - Material 3 Jetpack Compose redesign matching `Nexus.Desktop` (`#111318`, `#161920`, `#1D222B`, `#4F8CFF`), `NexusApplication` + `NexusAppContainer`, `NexusMainViewModel` (`StateFlow` + `collectAsStateWithLifecycle`), `SessionSnapshot`, System/Dark/Light theme persistence, and 7 user-facing screens (Home, My Devices, Nearby Devices, QR & Manual Pairing, Device Details, Settings, Connection Diagnostics).
  - **Physical Verification (Initial Run):** 9 of 10 user-reported tests passed; screen rotation caused unexpected app exit / ANR.
  - **Stabilization Fix & Physical Verification:** Replaced Activity-scoped `LifecycleEventObserver` in `MainActivity.kt` with application-level `ActivityLifecycleCallbacks` in `NexusApplication.kt` checking `!activity.isChangingConfigurations` and dispatching `onAppForegroundChanged` off the main thread in `NexusAppContainer.kt`; made `NsdDiscoveryManager.start()/stop()/refresh()` non-blocking on its dedicated worker; removed synchronous `ListenableFuture.get()` from `QrScannerScreen.kt` `onDispose`; preserved `showScanner` across rotation via `rememberSaveable` while keeping raw pairing payloads non-saved; added device-scoped `testTag`s in `DeviceCard.kt` for revoked status badge and disabled connect button. All 25 Android JVM unit tests and all 5 physical-device instrumentation tests passed on Motorola Edge 50 Fusion, and `android.injected.androidTest.leaveApksInstalledAfterRun=true` was verified.

## 2026-11-28 — Phase 4C: Android Background Connectivity
- **Serialized Lifecycle Ownership (`ConnectionLifecycleCoordinator.kt`):** Separated UI visibility (`isUiVisible`) from background service ownership (`isBackgroundEnabled`, `isServiceRunning`) while reusing the single `NexusAppContainer` (`NexusWebSocketClient`, `NsdDiscoveryManager`, `TrustedHostStore`).
- **Foreground Service & Notifications (`NexusConnectionService.kt`, `NexusNotificationHelper.kt`):** Added non-exported `connectedDevice` foreground service (`START_NOT_STICKY`), low-importance silent notification channel (`nexus_connection_channel`), `Open Nexus` and `Disconnect` immutable `PendingIntent` actions, and lock-screen-safe status strings (no message contents, IPs, keys, or secrets).
- **Preferences & UI (`AutoConnectPrefs.kt`, `SettingsScreen.kt`, `HomeDashboardScreen.kt`):** Added opt-in `"Keep connected in background"` toggle (default `false`), `POST_NOTIFICATIONS` permission handling with Active Apps fallback explanation, and battery/Doze/Force-Stop documentation.
- **Status:** Automated tests run below; physical Phase 4C background/lockscreen verification pending user testing.

## 2026-11-28 — Phase 4C Physical Verification & Phase 4D: Windows System Tray, Startup & Packaging
- **Phase 4C Physical Verification (User-Reported):** Passed all 10 user-reported physical tests (minimization, screen lock, background messaging/ping, host restart recovery, Wi-Fi recovery, notification disconnect, rotation, and idle connectivity). *(Dedicated background revocation, deep Doze, and long-term battery measurements were not separately verified.)*
- **Phase 4D Implementation:**
  - Added multi-resolution `src/Nexus.Desktop/Assets/nexus.ico`, `DesktopSettingsStore.cs`, `WindowsStartupService.cs`, `DesktopSingleInstance.cs`, `TrayIconService.cs`, and `ShutdownCoordinator.cs`.
  - Updated `Nexus.Desktop.csproj`, `App.xaml.cs`, `MainWindow.xaml`, `MainWindow.xaml.cs`, and `MainViewModel.cs` with tray/startup preferences, minimize/close-to-tray, `--minimized`, `AutoStartHostOnLaunch`, and `SessionEnding` support.
  - Added `installer/publish-desktop.ps1` (self-contained `win-x64` Release publish + `SHA256SUMS.txt`) and `installer/Nexus.Desktop.iss` (per-user Inno Setup 6 installer preserving `%LocalAppData%\Nexus`).
  - **Lifecycle Refinement:** Updated `MinimizeToTray` default to `false` so normal minimize keeps Nexus visible in the Windows taskbar by default while `CloseToTray` (`true` by default) shows a one-time balloon explaining that Nexus continues running in the system tray.
- **Status:** Automated tests, self-contained publish, and Inno Setup 6 installer compilation run below; physical Phase 4D verification pending user testing.

## 2026-11-29 — Phase 4E: Seamless Companion Connectivity & Integration Stabilization
- **Reference Repositories Studied:** `nectarlink` (`ae3bcec3e53d0291410f070ae0f6b22b3c23e734`), `TwinDesk` (`1cbfcb2c474b1d0de379ec55cc876f2057007c71`), `kdeconnect-android` (`294595095e0c7f3ff8592ce7125aad30fe3a1b07`), `kdeconnect-kde` (`3cfcfce59ff880da80eb2b027063d99cb07c49cf`).
- **Root Causes Diagnosed:** (1) `NsdDiscoveryManager` watched only `TRANSPORT_WIFI`, ignoring Android Hotspot + Mobile Data; (2) `ConnectionLifecycleCoordinator` did not re-trigger auto-connect when a host appeared after startup/retry exhaustion; (3) `NexusNotificationHelper` displayed `"Searching for trusted PC"` repeatedly; (4) `SupervisedLanHost` did not hook Windows `PowerModes.Resume`.
- **Changes Implemented:** Added `HostAnnouncementBroadcaster` (UDP `5444`) + `PowerModeChanged` resume hook + `BlePresenceAdvertiser` (`NXUS\x01` 13-byte WinRT beacon) in `Nexus.Runtime`; added `UdpDiscoveryListener`, hotspot interface detection, discovery-triggered reconnect in `ConnectionLifecycleCoordinator`, Smart Connect-style `NexusNotificationHelper`, `NexusCompanionManager`/`NexusCompanionService`, and opt-in `NexusBootReceiver` on Android.
- **Status:** Automated suites, APK, and Windows installer builds run below; physical Acer Aspire 7 + Motorola Android testing pending user verification.


## 2026-11-29 — Phase 4E Hardware Verification & Phase 5A: Secure Bidirectional File Transfer Engine
- **Phase 4E Physical Verification (Acer Aspire 7 + Motorola Edge 50 Fusion, Android 16 API 36):**
  - Passed all 6 physical tests (baseline LAN/WSS + CDM association, 95 ms host-restart reconnect with app closed & screen locked, Windows BT toggle fallback verification, notification-panel disconnect & manual reconnect, remote explicit disconnect + `instanceId` host-restart recovery, bidirectional chat & PC sleep/wake recovery).
  - Fixed 3 real-hardware issues during on-device testing: profile-less CDM fallback when `REQUEST_COMPANION_PROFILE_COMPUTER` is not granted on Android 16, keeping `NexusConnectionService` unfrozen during remote-disconnect passive UDP listening (`moto_freezer`), and baselining `remoteDisconnectInstanceId` on first post-disconnect announcement.
- **Phase 5A Implementation (`0.5.0` / `0.5.0-5a`):**
  - **Protocol & Sanitization (`Nexus.Core`, `android/.../protocol/`):** Added `file.transfer.v1` capability, `file.offer`, `file.accept`, `file.reject`, `file.progress`, `file.cancel`, `file.complete`, `file.failed`, `FileNameSanitizer`, and `ProtocolValidator` bounds.
  - **Windows (`FileTransferEngine.cs`, `SupervisedLanHost.cs`, `NexusHostRuntime.cs`, `Nexus.Desktop`):** Implemented Kestrel HTTPS streaming endpoints (`PUT /api/files/upload/{transferId}`, `GET /api/files/download/{transferId}`), single-use peer-bound tokens, 64 KB `ArrayPool` streaming with incremental SHA-256, `DriveInfo` space checks, temp-file cleanup, revocation/exit cancellation, and WPF `Files` UI.
  - **Android (`FileTransferManager.kt`, `NexusWebSocketClient.kt`, `NexusAppContainer.kt`, `HomeDashboardScreen.kt`):** Implemented SAF `OpenDocument` streaming upload, `MediaStore.Downloads` (`IS_PENDING`) streaming download with incremental SHA-256 verification, `StatFs` check, cancellation, and notifications.
  - **Status:** Automated .NET and Android tests/builds run below; physical hotspot transfer benchmarking (small, 100 MB, 1 GB, 5 GB) next.

## 2026-11-29 — Phase 5B: File Transfer UI and Queue Management (`0.5.1` / `0.5.1-5b`)
- **Windows (`Nexus.Core`, `Nexus.Runtime`, `Nexus.Desktop`):**
  - Added `Queued` and `Interrupted` transfer states and optional batch metadata (`BatchId`, `BatchIndex`, `BatchTotalFiles`, `BatchTotalBytes`) to `FileOfferPayload`.
  - Implemented `TransferHistoryStore.cs` (`transfer-history.json`, `Interrupted` on restart, `Clear` preserves received files) and `TransferQueueManager.cs` (sequential queue, EMA speed smoothing, `Cancel All`, `RemoveQueuedItem`, `RetryItem`, `AcceptIncomingBatch`/`RejectIncomingBatch`, per-device auto-accept disabled by default).
  - Updated `MainWindow.xaml`, `MainWindow.xaml.cs`, and `MainViewModel.cs` with multi-file `OpenFileDialog`, drag-and-drop (`DataFormats.FileDrop`), selected-batch preview, aggregate batch progress, queue item actions (`Accept`, `Reject`, `Cancel`, `Remove`, `Retry`, `Open File`, `Open Folder`), per-device auto-accept checkbox, and Transfer History UI.
- **Android (`android/`):**
  - Implemented `TransferHistoryStore.kt` (`transfer_history.json`), per-device `AutoConnectPrefs.isAutoAcceptEnabledForHost` (off by default), and sequential queue/batch/history/EMA-smoothing in `FileTransferManager.kt`.
  - Updated `NexusRuntimeGateway.kt`, `NexusAppContainer.kt`, `NexusUiState.kt`, `NexusMainViewModel.kt`, `NexusNavGraph.kt`, `MainActivity.kt`, and `HomeDashboardScreen.kt` with SAF `OpenMultipleDocuments`, persistable URI permissions, selected-files preview, batch progress, `Cancel All`, `Accept All`/`Reject All`, per-device auto-accept switch, and Transfer History (`Open`, `Retry`, `Clear History`).
- **Status:** Automated .NET (`Nexus.Core.Tests`, `Nexus.TlsClient.Tests`, `Nexus.Pairing.Tests`, `Nexus.Desktop.Tests`) and Android (`testDebugUnitTest` — 60 tests) suites passed; self-contained Windows EXE (`0.5.1`), Android debug APK (`0.5.1-5b`), and Inno Setup installer (`ProjectNexus-Setup-0.5.1-win-x64.exe` with scoped `TCP 5443` / `UDP 5353` `LocalSubnet` firewall rules) built.
- **Physical Verification & Stabilization (Acer Aspire 7 + Motorola Edge 50 Fusion):**
  - Fixed `SupervisedLanHost` debounce-token cancellation and per-IP bind resilience (`CanBindTcp`), plus bounded `%LocalAppData%\Nexus\host-runtime.log` diagnostics.
  - Wired `nsdDiscovery.hosts` → `wsClient.refreshDiscoveredEndpoints(...)` in `NexusAppContainer.kt`, added same-subnet `/24` endpoint prioritization in `NexusWebSocketClient.kt`, and reduced local LAN `connectTimeout` to `3s` in `PinnedTlsFactory.kt`.
  - Fixed `StackOverflowException` (`0xc00000fd`) caused by `RefreshTransferQueueAndHistory()` calling `SyncAutoAcceptToController()` → `SetAutoAcceptForDevice()` → `QueueChanged` recursion.
  - **User-Verified Result:** Single-file and multi-file transfers passed in both directions (Windows → Android and Android → Windows).

## Windows and Android interface refresh

The refreshed builds display version `0.5.2`. Android uses version code 6 for in-place USB updates from the previous debug build.

- Windows Overview groups host controls, QR pairing, and approval. The sidebar exposes Overview, My Devices, Files, and Settings.
- Android Home puts the current PC connection and file-transfer controls first. My Devices supports adding another PC after the first pairing.
- Both apps use neutral surfaces, an evergreen accent, and brief navigation transitions. The Android debug and instrumentation APKs built, and all 60 Android JVM tests passed.

### Home and Files revision (0.5.3)

- Android Home shows the PC name and the action available for its connection state. Files has separate Transfers and History tabs. Home links to incoming offers when approval is needed.
- Both apps use neutral surfaces and a blue action accent. Windows groups network details and diagnostic logs in a collapsed section of Overview. Android version code 7 supports updating over USB.
- All 60 Android JVM tests passed. The Compose navigation test passed on a USB-connected phone, including the history and disconnected file-picker checks. The Windows installer built, and Overview rendered with Connection details both collapsed and expanded.

## 2026-12-03 — Phase 5C: Native OS Integration (`0.5.4` / `versionCode = 8`)
- **Android (`ShareActivity.kt`, `ShareStaging.kt`, `ShareTransferService.kt`, `TransferNotifications.kt`, `NexusNotificationActionReceiver.kt`):**
  - Registered `ACTION_SEND` and `ACTION_SEND_MULTIPLE` in `AndroidManifest.xml`; added bounded temporary staging (`ShareStaging`) for non-persistable external URI grants with `StatFs` check and cleanup on completion/cancellation/failure.
  - Added compact `ShareActivity` confirmation sheet with trusted-device selection, offline status/retry, manual-disconnect respect, and `ShareTransferService` / `TransferNotifications` action handling.
- **Windows (`ExplorerShare.cs`, `ShareWindow.xaml`, `DesktopSingleInstance.cs`, `Nexus.Desktop.iss`):**
  - Added `--share` CLI entry point, untrusted path/Unicode validation, same-user single-instance IPC forwarding (`DesktopSingleInstance`), compact `ShareWindow` confirmation UI, and optional Inno Setup `SendTo\Send with Nexus.lnk` registration & cleanup.
- **Automated Verification:**
  - `.NET` suites: `Nexus.Core.Tests` (10/10), `Nexus.TlsClient.Tests` (15/15), `Nexus.Pairing.Tests` (16/16), `Nexus.Desktop.Tests` (15/15) all passed.
  - Android: `testDebugUnitTest` (including `ShareDeliveryTests`, `FileTransferManagerTests`), `assembleDebug`, and `connectedDebugAndroidTest` (`ExternalShareTest` — 3 tests on Motorola Edge 50 Fusion) all passed.
- **Status:** Windows Release EXE (`dist\Nexus.Desktop-win-x64\Nexus.Desktop.exe`), Inno Setup installer (`dist\installer\ProjectNexus-Setup-0.5.4-win-x64.exe`), and Android APK (`0.5.4`) built; ready for end-to-end physical share-sheet and Explorer verification.


## 2026-12-06 — Phase 5D & Phase 5E (v0.5.5 / `versionCode = 9`)

### Phase 5D Summary
- Implemented `file.transfer.v2` resumable transfers, `TransferCheckpointStore` (Windows & Android), `Paused` / `Disconnected` / `Recovering` states with bounded 5-attempt exponential-backoff recovery, nested folder + empty directory transfer (`EnqueueOutgoingFolder`, SAF `OpenDocumentTree`), `FileCollisionPolicy` (`Rename`, `Replace`, `Skip`), prefix SHA-256 verification on resume, and zero-copy direct streaming for large Android `content://` URIs.
- Physical verification (Acer Aspire 7 + Motorola Edge 50 Fusion) verified Android bottom-sheet share UI, Windows-to-Android folder transfer, auto-accept sync, pause/resume without re-prompting, and hotspot disconnect/reconnect recovery. Multi-GB (`>= 5 GB`) physical transfer remains unverified on hardware.

### Phase 5E Hardening & Benchmark Results (Loopback HTTPS TLS, Release)
- **Buffer sweep (100 MiB HTTPS PUT):** `64 KiB` (`119.3 MiB/s`, `1578 ms` CPU) vs `128 KiB` (`175.9 MiB/s` baseline / `198.9 MiB/s` post-opt, `938 ms` CPU) vs `256 KiB` (`167.1` / `196.5 MiB/s`) vs `512 KiB` (`145.4` / `192.5 MiB/s`). Selected `128 KiB` default.
- **5 GiB HTTPS Upload:** `85.2 MiB/s` (`60,090.9 ms`, `89,625 ms` CPU, `4` Gen0) → `98.0 MiB/s` (`52,250.8 ms`, `78,312 ms` CPU, `1` Gen0) after `128 KiB` buffer + `32 MiB` checkpoint interval. Peak working set bounded at `96.1 MiB`.
- **5 GiB HTTPS Download:** `72.4 MiB/s` (`70,716.8 ms`, `92,109 ms` CPU) → `78.1 MiB/s` (`65,568.8 ms`, `75,188 ms` CPU).
- **Security & Stability:** Cross-peer checkpoint hijack rejection (`forbidden`), overflow-safe `Content-Length` bounds, stale `.nexus-part-*` cleanup (`> 7 days` unreferenced), `SecurityException` revoked-URI handling on Android, OkHttp TLS client reuse, and WPF UI-thread history refresh decoupling.
- **Test Suites:** `Nexus.Core.Tests` (10/10), `Nexus.Pairing.Tests` (20/20), `Nexus.Desktop.Tests` (15/15), Android `testDebugUnitTest` (70/70).

### Outstanding Phase 5E Verification Items
- Physical multi-GB (`>= 5 GB`) transfers, battery consumption, thermal behavior, and multi-GB recovery remain pending physical-device verification.
- Repeat `1 GiB` loopback benchmark (`dotnet run -c Release --project tests/Nexus.TransferBenchmark`, 2026-12-08): measured `164.5 MiB/s` upload (`6,224.3 ms`, `0/0/0` GC) and `134.0 MiB/s` download (`7,643.5 ms`, `2/0/0` GC), with `100 MiB` at `186.1 MiB/s` upload / `182.8 MiB/s` download, `1.76 ms/write` checkpoint overhead, and `609.6 MiB/s` SHA-256 — confirming the earlier `117.4 / 105.4 MiB/s` dip was transient host load rather than a persistent code regression.

## 2026-12-06 — Phase 6A: Secure Universal Clipboard Engine (v0.6.0 / `versionCode = 10`)
- **Protocol (`clipboard.sync.v1`, backward-compatible with `clipboard.v1`):** Added `clipboard.sync` (`ClipboardSyncPayload` with `syncId`, `originDeviceId`, `sequenceNumber`, `contentType`, `text`, `contentHash`, `createdAtUtc`) and `clipboard.ack` (`ClipboardAckPayload` with `applied`, `pending_manual_copy`, `rejected`, `unsupported` statuses). Bounded to `8,192` chars / `12 KiB` UTF-8 payload and `16 KiB` serialized WebSocket envelope, with mandatory SHA-256 `contentHash` and authenticated origin-identity binding.
- **Windows (`ClipboardSyncEngine` + `MainWindow`):** Added Win32 `AddClipboardFormatListener` (`WM_CLIPBOARDUPDATE`), bounded lock retries (`ExternalException`), `UnicodeText`-only reading, password-manager marker filtering (`Clipboard Viewer Ignore`, `ExcludeClipboardContentFromMonitorProcessing`, `CanIncludeInClipboardHistory`), `CanIncludeInClipboardHistory = 0` / `CanUploadToCloudClipboard = 0` on received writes, independent master / auto-send / auto-receive per-device opt-in settings (`DesktopSettings`), session sequence & local generation tracking, 10/10s rate limiting, and **Send Clipboard** + **Copy Received Text** UI in `My Devices`.
- **Android (`ClipboardSyncManager` + `AndroidClipboardBridge`):** Added focus-aware `OnPrimaryClipChangedListener` (`MainActivity.onWindowFocusChanged`), `ClipDescription.EXTRA_IS_SENSITIVE` (API 33+) blocking, synchronous main-thread `writePrimaryText` with `pending_manual_copy` fallback when backgrounded, independent master / auto-send / auto-receive per-device opt-in (`AutoConnectPrefs`), and **Universal Clipboard**, **Send clip**, and **Copy received** UI in `Files`.
- **Privacy & Security:** Clipboard text and content hashes are never written to logs, transfer history, or settings files; pending manual-copy text is held in short-lived memory only and cleared on disable, disconnect, or revocation.
- **Tests & Artifacts:** `Nexus.Core.Tests` (10/10), `Nexus.Pairing.Tests` (20/20), `Nexus.Desktop.Tests` (16/16), Android `testDebugUnitTest` (71/71). Built `ProjectNexus-Setup-0.6.0-win-x64.exe` and `app-debug.apk` (`versionCode = 10`, `versionName = "0.6.0"`). Physical cross-device clipboard verification remains pending.

## 2026-12-07 — Phase 6A.1 Smart Clipboard (v0.6.1, version code 11)

- Replaced the Android clipboard bridge with a native provider and coordinator. A synchronous clipboard write cannot be left queued after a timeout. Android confirms focused writes by readback and reports unconfirmed background writes with a manual fallback.
- Windows now registers for clipboard notifications only when a connected, opted-in device needs them. The native adapter checks clipboard revisions and Windows privacy formats.
- Added per-peer rate limits, legacy-only sequence handling, session-bound send and receive, stale acknowledgement checks, simultaneous-copy rules, and a 60-second in-memory fallback.
- [Audit, reference source and licenses, changed files, and verification](SMART_CLIPBOARD.md).

## 2026-12-08 — Phase 6 Final Completion: Standard Smart Clipboard (v0.6.3 / `versionCode = 13`)
- **Architectural Scope:** Standardized permanently on standard Android public APIs (no Shizuku, root, Wireless Debugging, Accessibility Service, or background polling; Elevated Mode removed from documentation and roadmap).
- **Duplicate Transfer & Private Media Cache:** Fixed duplicate Windows-to-Android clipboard image sends via per-peer SHA-256 deduplication (`TryClaimImageSend`, 3s auto-send window while preserving manual resends) and routed Windows-to-Android `clipboard_image` transfers into a private bounded `ClipboardMediaCache` (`cacheDir/nexus-clipboard`, 25 MiB max image, 64 MiB max cache, 30-minute TTL, active-image protection, no Gallery/Downloads/MediaStore writes or duplicate file notifications, explicit **Save to Gallery** action), plus matching Windows `%TEMP%\NexusClipboard` cleanup and a `FileTransferEngine` completion/verification race fix (`PendingRemoteComplete`).
- **Seamless Clipboard UX & Multimedia:** Added translucent `1x1` `Theme.Nexus.ClipboardOverlay` for `ClipboardSendActivity` (`ACTION_PROCESS_TEXT` and clipboard text), Quick Settings `SendClipboardTileService` (`requestAddTileService` on API 33+), `"Send clipboard"` notification action, `ShareActivity` clipboard text routing (`Send to Clipboard`, while Android-to-Windows image/screenshot sharing uses the standard `Send` file-transfer flow), rich `text/html` fallback, Windows `Win+V` opt-in (`IncludeReceivedClipsInHistory`, cloud upload always disabled), silent clipboard media transfers without ordinary File Sent/Received notifications, and Windows `CF_HDROP` received-file clipboard copy opt-in.
- **Management & Encrypted Local History:** Added Pause/Resume clipboard sync controls, DPAPI (Windows) and Android Keystore AES-256-GCM (Android) opt-in local clipboard history (disabled by default, 50 entries / 7-day retention, sensitive entries excluded, copy/delete/clear, safe URL/email/phone context actions).
- **Tests & Artifacts:** `Nexus.Core.Tests` (10/10), `Nexus.Pairing.Tests` (20/20), `Nexus.Desktop.Tests` (16/16), Android `testDebugUnitTest` + `assembleDebug`, and `ProjectNexus-Setup-0.6.3-win-x64.exe` + `dist/SHA256SUMS-0.6.3.txt`. Physical verification on Windows + Android (`ZA222R4SZP`) pending user install authorization.

## 2026-12-10 — Feature 9: Notification Mirroring (`notifications.v1`)
- **Protocol (`ProtocolModels.cs/.kt`, `NotificationProtocol.cs/.kt`):** Added `"notifications.v1"` capability and 9 message types (`notification.status`, `notification.post`, `notification.remove`, `notification.sync`, `notification.dismiss`, `notification.dismiss_all`, `notification.dismiss.ack`, `notification.mark_read`, `notification.mark_read.ack`, plus `"marked_read"` removal reason), strict ISO-8601 UTC timestamp validation, identity-bound canonical SHA-256 `contentHash`, dynamic UTF-8 envelope packing (`<= 16,384` bytes / `15,360` safe split budget), `<= 100` managed cap, `<= 32` batch size, `<= 25` manifest chunk size, and strict 5-level `notification.status` precedence invariants.
- **Windows (`NotificationSyncEngine.cs`, `SecureWebSocketHandler.cs`, `NexusHostRuntime.cs`, `Nexus.Desktop/`):** Implemented RAM-only mirrored feed with atomic `PendingSnapshotBuffer` staging, pause/abort/timeout/superseding `DiscardedSyncIds` fencing, two-phase dismiss and per-card **Mark as read** action (`PendingAck` 10s -> `AwaitingRemoval` 8s, disconnect -> `Failed`), `24h` TTL / `15m` offline retention grace, `Notifications` sidebar section with per-device opt-in (`DesktopSettingsStore`, synced immediately on `StartAsync`), privacy redaction (`HideNotificationContent` aware of phone/PC redaction state), single-line coalesced Windows tray alerts, and metadata-only logging.
- **Android (`AndroidManifest.xml`, `NexusNotificationListenerService.kt`, `NotificationMirrorManager.kt`, `SettingsScreen.kt`):** Implemented `NotificationListenerService` with `<queries>` launcher visibility + embedded `ApplicationInfo` fallback for app names, native `SEMANTIC_ACTION_MARK_AS_READ` `PendingIntent` execution (excluding Activity/Reply actions) + clearable cancel fallback and RAM-only per-key/per-conversation read watermarks so marked-read messages stay suppressed and only subsequent unread messages display, serialized background manager executor and callback-free `sendLock`, null-safe `activeNotifications` handling, `MessagingStyle` (`sender_person`/`EXTRA_HISTORIC_MESSAGES`/media placeholders) and `InboxStyle` priority ahead of collapsed `EXTRA_TEXT` counts, standalone summary & deterministic >256-char key mapping, `ON_RESUME` permission refresh + Android 13+ Restricted Settings guidance + Background Sync integration for screen-off/background mirroring, bounded `requestRebind` recovery, allowlist/blocklist app filters, optional pre-send redaction, top-100 `(postTimeMs DESC, key ASC)` ranking, reason-grouped `notification.remove`, and two-phase single/batch dismissal.
- **Automated Verification:** `Nexus.Core.Tests` (14/14), `Nexus.Pairing.Tests` (20/20), `Nexus.Desktop.Tests` (18/18), `Nexus.TlsClient.Tests` (15/15), and Android `testDebugUnitTest` (91/91) passed; `:app:compileDebugAndroidTestKotlin` compiled `NotificationListenerInstrumentationTest` (`adb devices -l` empty, so physical/emulator instrumentation run remains pending).

## 2026-12-11 — Feature 10: Device Information & Battery Status (`device.info.v1`) & Unified Messages Tree
- **Protocol (`ProtocolModels.cs/.kt`, `DeviceInfoProtocol.cs/.kt`):** Added `"device.info.v1"` capability and 4 message types (`device.info.snapshot`, `device.info.update`, `device.info.status`, `device.info.request`), closed enums for charging state (`charging`/`discharging`/`full`/`not_charging`/`unknown`), power source (`ac`/`usb`/`wireless`/`dock`/`none`/`unknown`), battery health (`good`/`overheat`/`dead`/`over_voltage`/`unspecified_failure`/`cold`/`unknown`), coarse network transport (`wifi`/`cellular`/`ethernet`/`other`/`none`/`unknown` — no raw SSID/BSSID/carrier/MAC/serial/IMEI), nullable OEM/API fields (`batteryTemperatureCelsius`, `batteryHealth`, `powerSaveMode`, `batteryPresent`, `batteryPercent`, `networkTransport`), strict ISO-8601 UTC `capturedAtUtc`, `replyTo` refresh correlation, `<= 16,384`-byte UTF-8 envelope validation, and monotonic session-scoped `sequenceNumber` semantics.
- **Android (`DeviceInfoProvider.kt`, `DeviceInfoReporter.kt`, `NexusWebSocketClient.kt`, `NexusRuntimeGateway.kt`, `AutoConnectPrefs.kt`, `NexusUiState.kt`, `NexusMainViewModel.kt`, `DeviceDetailsScreen.kt`, `SettingsScreen.kt`):** Implemented standard Android SDK telemetry capture without extra permissions (`Build.*`, sticky `ACTION_BATTERY_CHANGED`, `PowerManager.isPowerSaveMode`, `ConnectivityManager` transport), connected-only dynamic broadcast/`NetworkCallback` observation (zero background polling loops), serialized executor reporting with `2,000 ms` update debounce, `>= 0.5 °C` thermal hysteresis, `3,000 ms` manual refresh cooldown, synchronous per-host `AutoConnectPrefs` opt-out (`device_telemetry_<hostId>`) emitting `device.info.status (disabled / user_disabled | session_start)` and clearing on host forget, and live Device Details & Privacy settings controls.
- **Windows (`DeviceTelemetryEngine.cs`, `SecureWebSocketHandler.cs`, `NexusHostRuntime.cs`, `DesktopSettingsStore.cs`, `FeatureCapabilityRegistry.cs`, `MainViewModel.cs`, `CompactLiquidBatteryIndicator.xaml/.cs`, `HomeView.xaml`, `WorkspaceView.xaml`, `SettingsView.xaml`):** Implemented RAM-only per-device telemetry storage (never persisted to disk or written in plaintext logs) with `15/10s` burst limit, `3s` refresh cooldown, `"Offline · Last known ..."` disconnect indicator, immediate cleanup on `user_disabled`/`DeviceRevoked`/shutdown, additive `DisabledDeviceTelemetryIds` setting (preserving `SettingsVersion = 3`), live Home hero telemetry projection with the compact native WPF `CompactLiquidBatteryIndicator` (percentage-driven Green/Amber/Red fill, subtle wave animation respecting `ReducedMotion`, charging bolt, and muted offline/unavailable states) & Workspace Device Health cards (with honest unavailable-field messaging), manual Refresh command, and Feature 9 coexistence isolation.
- **Unified Messages Hub & Dynamic Channel Tree (`MainWindow.xaml`, `MessageChannelClassifier.cs`, `MessagesView.xaml`, `MainViewModel.cs`, `App.xaml.cs`):** Consolidated duplicate `Alerts` and placeholder `Messages` rail items into one **Messages** destination backed by Feature 9's live stream, building an interactive expandable tree (`Messages -> |- SMS / |- WhatsApp / |- Telegram / |- <Chat Apps> / |- Other alerts`) with per-sender/app sub-branches, branch selection filtering, and auto-fallback when branches empty.
- **Automated Verification:** `Nexus.Core.Tests` (18/18), `Nexus.Pairing.Tests` (20/20), `Nexus.TlsClient.Tests` (15/15), `Nexus.Desktop.Tests` (26/26), and Android `testDebugUnitTest` (111/111) passed; `assembleDebug` and `:app:compileDebugAndroidTestKotlin` succeeded. Live physical Android + Windows cross-device runtime verification remains pending device attachment.
