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

## Phase 3 — Security, Discovery & Authenticated Pairing *(In Progress — Subphase 3D Physically Verified; Subphase 3E Implemented, Pending Physical Verification)*
- **3A — Protocol & Security Architecture *(Complete)*:** `Nexus.Core` v1 camelCase JSON envelope, `protocolVersion`/`minProtocolVersion` negotiation, `hello`/`welcome` capability negotiation, shared fixtures, `docs/PROTOCOL.md`, and `docs/THREAT_MODEL.md`.
- **3B — Encrypted Communication *(Complete)*:** `Nexus.Host` HTTPS/`wss://`-only server (TLS 1.2/1.3), ECDSA P-256 certificate persisted with Windows DPAPI CurrentUser, `PinnedCertificateValidator`, and `Nexus.TlsClient.Tests`.
- **3C — Device Identity & Secure Pairing *(Complete — Physically Verified)*:** Persistent ECDSA P-256 identities (DPAPI on Windows, Android Keystore on Android), SQLite `TrustedDeviceStore`, Android AES-256-GCM `TrustedHostStore`, QR pairing (`QRCoder` PNG + CameraX/ML Kit), and session-bound challenge-response authentication. Verified on Windows and Motorola Android.
- **3D — Automatic Device Discovery *(Complete — Physically Verified)*:** mDNS/DNS-SD (`_nexus._tcp.local.`) with explicit `--lan` hosting, LAN-only filtering, Android `NsdManager` discovery, and zero-trust endpoint recovery. Physical verification passed for automatic discovery, authentication, messaging, and host restart.
- **3E — Automatic Connection Management & Network Recovery *(Implemented — Pending Physical Verification)*:** Foreground auto-connect to a selected preferred host, bounded exponential backoff with jitter, 15s/10s `ping`/`pong` heartbeat, generation-guarded single-session ownership, manual disconnect persistence, terminal security-failure stop, and supervised Windows `--lan` listener rebinding.
- **3F — Integration & Security Testing:** Negative security tests and physical Windows-to-Android verification.

## Phase 4 — Native Clients *(Planned)*
- Windows desktop application (C#, .NET, WPF).
- Android application (Kotlin, Jetpack Compose).

## Phase 5+ — Ecosystem Continuity Features *(Long-Term)*
- Bidirectional file transfer
- Clipboard synchronization
- Notification synchronization
- Device and battery information
- Screen mirroring and remote device control (scoped, no unrestricted command execution)
- Continuity camera, workspace handoff, cross-device automation, and universal search
