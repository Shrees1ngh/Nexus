# Nexus Roadmap

Nexus is developed incrementally. Future phases will only begin after the current phase is tested and approved.

## Phase 1 — Communication Prototype *(Complete — Verified 2026-11-25)*
- Minimal ASP.NET Core (.NET 11) web server.
- Browser-based UI for Windows and Android over local Wi-Fi.
- Temporary startup access token (192-bit random) and in-memory message exchange (100-message cap, 16 KB body limit).
- Real server reachability and authentication status reporting.
- Verified with automated smoke tests and physical Android-to-Windows LAN testing (observed ~2.5s HTTP polling delay motivates Phase 2).

## Phase 2 — Real-Time Communication *(Complete — Verified 2026-11-25)*
- Native ASP.NET Core WebSockets (`/ws`) with first-frame authentication and complete `Origin` validation.
- Instant server-to-client message push with shared `JsonSerializerDefaults.Web` camelCase contract, eliminating continuous HTTP polling.
- Exponential backoff reconnection, `ping`/`pong` heartbeat with `performance.now()` RTT measurement, and `?afterId=` missed-message recovery.
- Verified with automated smoke tests, real-server two-browser E2E tests, and physical Android-to-Windows LAN testing.

## Phase 3 — Security, Discovery & Authenticated Pairing *(Complete — Physically Verified)*
- **3A — Protocol & Security Architecture *(Complete)*:** `Nexus.Core` v1 camelCase JSON envelope, `protocolVersion`/`minProtocolVersion` negotiation, `hello`/`welcome` capability negotiation, shared fixtures, `docs/PROTOCOL.md`, and `docs/THREAT_MODEL.md`.
- **3B — Encrypted Communication *(Complete)*:** `Nexus.Host` HTTPS/`wss://`-only server (TLS 1.2/1.3), ECDSA P-256 certificate persisted with Windows DPAPI CurrentUser, `PinnedCertificateValidator`, and `Nexus.TlsClient.Tests`.
- **3C — Device Identity & Secure Pairing *(Complete — Physically Verified)*:** Persistent ECDSA P-256 identities (DPAPI on Windows, Android Keystore on Android), SQLite `TrustedDeviceStore`, Android AES-256-GCM `TrustedHostStore`, QR pairing (`QRCoder` PNG + CameraX/ML Kit), and session-bound challenge-response authentication. Verified on Windows and Motorola Android.
- **3D — Automatic Device Discovery *(Complete — Physically Verified)*:** mDNS/DNS-SD (`_nexus._tcp.local.`) with explicit `--lan` hosting, LAN-only filtering, Android `NsdManager` discovery, and zero-trust endpoint recovery. Physical verification passed for automatic discovery, authentication, messaging, and host restart.
- **3E — Automatic Connection Management & Network Recovery *(Complete — Physically Verified)*:** Foreground auto-connect to a selected preferred host, bounded exponential backoff with jitter, 15s/10s `ping`/`pong` heartbeat, generation-guarded single-session ownership, manual disconnect persistence, terminal security-failure stop, and supervised Windows `--lan` listener rebinding. Physically verified across all 7 user-reported scenarios.
- **3F — Security, Stability & Integration Remediation *(Complete — Physically Verified)*:** Atomic revocation (`device_revoked`) & pairing commit ownership (`Committing`), per-rebind Kestrel cancellation, Android `TrustedHostStore` fail-closed preservation, clock-skew & per-IP auth rate limiting, `docs/SECURITY-REVIEW.md`, and expanded negative security tests. Physically verified by user.

## Phase 4 — Native Clients *(In Progress)*
- **4A — Windows Desktop Application (`src/Nexus.Runtime/` & `src/Nexus.Desktop/`) *(Complete — Physically Verified)*:** Shared `Nexus.Runtime` engine with `RuntimeOwnershipGuard`, WPF MVVM Windows 11-inspired dark UI, Overview dashboard, My Devices (online/offline/revoked + revocation + bidirectional `chat.message` & `ping` RTT), in-memory QR pairing with live countdown & approval dialog, and Settings. User-reported physical verification passed 9 checks (desktop launch, automatic authentication, bidirectional messaging, desktop-initiated ping, QR generation/cancellation, host shutdown, and application restart); dedicated physical fresh pairing approval, revocation, and cross-process ownership-conflict checks remain untested physically.
- **4B — Native Android Application Redesign (`android/`) *(Complete — Physically Verified)*:** Material 3 Jetpack Compose UI matching `Nexus.Desktop`, MVVM + `StateFlow`, `NexusApplication` / `NexusAppContainer`, Home/Devices/Nearby/Pairing/Device Details/Settings/Diagnostics screens, dark/light/system themes, and preserved Phase 3F security/transport engine. All 25 Android JVM unit tests and all 5 physical-device instrumentation tests passed on Motorola Edge 50 Fusion, including rotation stabilization and Gradle APK preservation (`android.injected.androidTest.leaveApksInstalledAfterRun=true`).
- **4C — Background Connectivity *(Complete — Physically Verified)*:** Opt-in `"Keep connected in background"` toggle, serialized `ConnectionLifecycleCoordinator`, non-exported `NexusConnectionService` (`connectedDevice`, `START_NOT_STICKY`), silent ongoing notification (`Open Nexus` / `Disconnect`), and background discovery/network recovery. Passed all 10 user-reported physical tests (minimization, screen lock, background messaging/ping, host restart, Wi-Fi recovery, notification disconnect, rotation, and idle connectivity). *(Dedicated background revocation, deep Doze, and long-term battery measurements remain unverified.)*
- **4D — Windows System Tray, Startup & Packaging *(Implemented — Lifecycle Refined)*:** `TrayIconService` (`NotifyIcon` + Explorer restart hook), taskbar-visible normal minimize (`MinimizeToTray = false` default), close-to-tray with in-app modal, `ShutdownCoordinator` (`SessionEnding` safe), `WindowsStartupService` (`HKCU\...\Run`), `DesktopSingleInstance`, multi-res `nexus.ico`, self-contained `win-x64` publish, and compiled Inno Setup 6 installer (`ProjectNexus-Setup-0.4.0-win-x64.exe`).
- **4E — Seamless Companion Connectivity & Integration Stabilization *(Implemented — Pending Physical Verification)*:** Hotspot-aware discovery (`NsdDiscoveryManager` + rate-limited UDP `5444` announcements), `PowerModeChanged` resume rebind, discovery-triggered `ConnectionLifecycleCoordinator` auto-reconnect, Smart Connect-style quiet notification (`Nexus` / `<Host> is online`), optional `BlePresenceAdvertiser` + `NexusCompanionService` (`CompanionDeviceManager`), and opt-in `NexusBootReceiver`.

## Phase 5+ — Ecosystem Continuity Features *(Long-Term)*
- Bidirectional file transfer
- Clipboard synchronization
- Notification synchronization
- Device and battery information
- Screen mirroring and remote device control (scoped, no unrestricted command execution)
- Continuity camera, workspace handoff, cross-device automation, and universal search
