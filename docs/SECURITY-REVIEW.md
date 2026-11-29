# Nexus Phase 3 Security Review (Subphase 3F)

This document records the Subphase 3F security, stability, and integration audit of Project Nexus across Windows (`Nexus.Core`, `Nexus.Host`) and Android (`android/`).

> **Scope & Honesty Note:** Automated and physical tests verify the implemented Phase 3A–3F scope on local Wi-Fi. Nexus is **not** yet a finished production product; native desktop/mobile UIs, background services, and ecosystem features belong to Phase 4+.

---

## 1. Audit Findings & Remediation Status

| ID | Severity | Finding | Status |
| :--- | :--- | :--- | :--- |
| **F-01** | **High** | `SupervisedLanHost` used process-wide shutdown token for Kestrel WebSocket handlers, delaying LAN rebind shutdown by up to 5s when sockets were open. | **Fixed** — Per-instance `CancellationTokenSource` cancelled before `app.StopAsync()`, with idempotent disposal. |
| **F-02** | **Medium** | Missing explicit max-length / control-character bounds on `DeviceName` (1–64), `DeviceKind` (1–32), and `ChatMessagePayload.Text` (1–2,000), plus log sanitization. | **Fixed** — Enforced in `ProtocolValidator`, `PairingManager`, and `SecureWebSocketHandler`; Android enforces 16 KB incoming envelope cap before JSON parsing. |
| **F-03** | **Medium** | `HandleAuthResponse` did not validate `authResp.TimestampUtc` clock skew. | **Fixed** — Enforced `±5 minutes` clock-skew window against UTC now. |
| **F-04** | **Medium** | Missing per-IP failed-authentication rate limiting in `SecureWebSocketHandler`. | **Fixed** — Added 5-attempt per-IP exponential backoff + 60s cooldown with bounded 1,024-entry eviction. |
| **F-05** | **Medium** | `HostIdentityManager` lacked cross-process `Mutex`; `TrustedHostStore.upsertHost`/`removeHost` used unsafe `getOrDefault(emptyList())` on corrupted files. | **Fixed** — Added named `Mutex` in `HostIdentityManager`; `TrustedHostStore` now fails closed and preserves corrupted encrypted files via atomic `Files.move`. |
| **F-06** | **Low** | TLS certificate SAN vs. dynamic LAN IP documentation clarity. | **Verified** — Exact SHA-256 leaf pinning + ECDSA P-256 profile enforced on both platforms without bypasses. |
| **F-07** | **Low** | `NsdDiscoveryManager` lacked discovery-generation guard across repeated `start()`/`stop()` and `NetworkCallback`s. | **Fixed** — Added `AtomicLong discoveryGeneration`, active Wi-Fi network tracking, and bounded 32-item `resolveQueue`. |
| **F-08** | **Low** | Formal Phase 3 security review document missing. | **Fixed** — Created `docs/SECURITY-REVIEW.md`. |
| **F-09** | **High** | **Revocation & Authorization Atomicity:** `RevokeDeviceAndDisconnect` cancelled `SessionCts` before the send loop could flush `device_revoked`, and `HandleAuthResponse` read `TrustedDeviceStore` outside a shared lock with revocation. | **Fixed** — Added `_authRevokeLock` serializing revocation, final auth check, and `chat.message` auth; added `ProtocolErrorCodes.DeviceRevoked` (`device_revoked`) with 150ms best-effort flush; Android persists `revokedAtUtc` across restarts. |
| **F-10** | **High** | **Pairing Commit Race:** `HandlePairCommit` verified signatures outside `_lock` without claiming exclusive commit ownership, allowing `CancelActiveSession` / replacement races. | **Fixed** — Added `SessionState.Committing`, `CancelRequested` flag, and final atomic commit gate under `_lock`. |
| **F-11** | **High** | **Android Stale Callback & Endpoint Crowd-Out:** `handlePairAck`/`handleAuthOk` wrote to `TrustedHostStore` before final generation checks; spoofed mDNS entries could crowd out all saved endpoints; jitter could exceed `maxDelayMs`. | **Fixed** — All `TrustedHostStore` writes and `auth.ok`/`pair.ack` validations are gated under `stateLock` with `gen` + `activeWebSocket` + `authChallengeOutstanding` checks; `buildBoundedCandidates` reserves at least 1 stored endpoint; `ReconnectPolicy` clamps jittered delay to `maxDelayMs`. |

---

## 2. Dependency Vulnerability Audit

- **.NET (`dotnet list package --vulnerable --include-transitive`):**
  - `Nexus.Host` (`Makaretu.Dns.Multicast.New 0.38.0`, `Microsoft.Data.Sqlite 11.0.0`, `QRCoder 1.9.0`, `System.Security.Cryptography.ProtectedData 11.0.0`): **0 known vulnerable packages**.
  - `Nexus.Prototype`: **0 known vulnerable packages**.
- **Android (`android/gradle/libs.versions.toml`):**
  - Uses pinned Compose BOM `2026.05.00`, `okhttp 4.12.0`, `kotlinx-serialization-json 1.8.1`, `camerax 1.4.2`, `mlkit:barcode-scanning 17.3.0`. *(Note: Automated Gradle CVE plugin scanning is not configured in this minimal test project; dependencies are pinned to current stable releases.)*

---

## 3. Residual Risks & Limitations

1. **Foreground-Only Android Connectivity:** Background services (`FOREGROUND_SERVICE_CONNECTED_DEVICE`) are intentionally deferred to Phase 4.
2. **Physical Keystore Instrumentation:** `KeystoreInstrumentationTest` (including corrupted `paired_hosts.enc` fail-closed preservation) requires an attached physical Android device or emulator to execute `connectedDebugAndroidTest`.
3. **Router AP Isolation / UDP 5353 Blocking:** Some Wi-Fi networks block mDNS multicast; manual QR pairing and saved-endpoint `Connect` remain the supported fallback.
4. **Application-Layer Frame Limits:** Enforcing a 16 KB limit in `NexusWebSocketClient.handleIncomingText` and `SecureWebSocketHandler` prevents oversized JSON parsing, though underlying WebSocket transport buffering occurs in Kestrel / OkHttp before the complete text frame is delivered.

---

## 4. Phase 4A Readiness & Status

- **Phase 3A–3F** capabilities and remediations (`F-01`–`F-11`) are complete and physically verified by the user.
- **Phase 4A (`Nexus.Runtime` & `Nexus.Desktop`)** reuses the audited Phase 3F engine in-process with `RuntimeOwnershipGuard` preventing concurrent CLI/Desktop access to the same `%LocalAppData%\Nexus` data directory, in-memory QR rendering (no temp QR files on disk in Desktop), and no unauthenticated local/LAN management endpoints.
- **Disclaimer:** No independent third-party penetration test has been performed; Nexus remains under active incremental development and is not yet a finished production product. Automated Android Gradle CVE plugin scanning remains an open tooling item.

## Phase 4B–4D Security Notes
- **Android Background Service (`NexusConnectionService.kt`):** Declared `android:exported="false"` with `foregroundServiceType="connectedDevice"` and `START_NOT_STICKY`. Ongoing notification `PendingIntent`s use `FLAG_IMMUTABLE` and never expose message contents, IP addresses, keys, or pairing secrets on the lock screen.
- **Desktop Single Instance & Startup (`DesktopSingleInstance.cs`, `WindowsStartupService.cs`):** Uses current-user ACL-scoped `MutexAcl` and `EventWaitHandleAcl` solely for window restoration (no IPC commands or unauthenticated endpoints). Windows startup registration (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`) rejects `dotnet.exe`, `bin\Debug`, `bin\Release`, and temporary paths, registering only verified installed executables.
- **Windows Installer (`installer/Nexus.Desktop.iss`):** Per-user non-administrative install (`%LocalAppData%\Programs\Nexus`) preserving `%LocalAppData%\Nexus\` (DPAPI cert/identity, SQLite pairings, `desktop-settings.json`) on upgrade and uninstall. **Unsigned development release:** `Nexus.Desktop.exe` and `ProjectNexus-Setup-0.4.0-win-x64.exe` are unsigned and may trigger Windows SmartScreen warnings.
