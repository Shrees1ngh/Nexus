# Nexus Roadmap

Nexus is developed incrementally. Future phases will only begin after the current phase is tested and approved.

## Phase 1 — Communication Prototype *(Current)*
- Minimal ASP.NET Core (.NET 11) web server.
- Browser-based UI for Windows and Android over local Wi-Fi.
- Temporary startup access token and in-memory message exchange.
- Real server reachability and authentication status reporting.

## Phase 2 — Real-Time Transport & Device Discovery *(Planned)*
- Upgrade from HTTP polling to WebSockets for instant bidirectional messaging.
- Automatic local network discovery using mDNS.
- Basic device capability/status reporting (e.g., device name, connection state).

## Phase 3 — Security & Authenticated Pairing *(Planned)*
- TLS encryption for local network traffic.
- Authenticated device pairing flow and persistent trusted device registry (SQLite).
- Verified device identities replacing self-declared sender names.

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
