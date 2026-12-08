# AGENTS.md — Persistent Engineering Instructions for Project Nexus

## Project Identity

Nexus is a brand-independent, privacy-focused ecosystem connecting Windows and Android devices.
The project is built incrementally with beginner-friendly explanations.

## Planned Technology Stack

- **Windows:** C#, .NET (`net11.0` / `net11.0-windows`), WPF (`windows/src/Nexus.Desktop/`, `System.Windows.Forms.NotifyIcon` tray) + shared `windows/src/Nexus.Runtime/`, Inno Setup 6 (`windows/installer/Nexus.Desktop.iss`)
- **Android:** Kotlin, Jetpack Compose (`android/`)
- **Networking:** HTTPS, WSS (`wss://` only in Phase 3+)
- **Data Exchange:** JSON (`JsonSerializerDefaults.Web` camelCase)
- **Device Discovery:** mDNS (`_nexus._tcp.local.`)
- **Security:** TLS 1.2/1.3 exact leaf pinning, ECDSA P-256 identity & challenge-response, DPAPI / Android Keystore
- **Storage:** SQLite (`Microsoft.Data.Sqlite`) on Windows; Android Keystore AES-256-GCM on Android

Do not introduce additional programming languages, frameworks, or external dependencies without explaining and justifying their necessity and obtaining user approval.

## Engineering Rules

1. Build incrementally, one module at a time. Do not implement future phases prematurely.
2. Prefer simple, modular, and maintainable architecture.
3. Follow official platform APIs and permission requirements.
4. Avoid unnecessary dependencies and premature optimization.
5. Explain important implementation decisions in beginner-friendly language.
6. Never generate fake functionality or fabricated test results.
7. Keep documentation (`README.md`, `docs/ARCHITECTURE.md`, `docs/ROADMAP.md`, `docs/DEVELOPMENT_LOG.md`) synchronized with implementation.
8. Never commit secrets, credentials, access tokens, or machine-specific configuration.
9. Do not modify firewall settings, install software, or commit/push to GitHub without explicit user approval.
10. Test every implemented feature before moving forward.
11. Prefer local-first communication and privacy by design.
12. Do not implement unrestricted remote command execution.

## Repository Structure

- `android/` — Android Gradle project (Kotlin + Jetpack Compose).
- `windows/` — Windows `.NET 11` solution (`windows/Nexus.slnx`), `src/`, `tests/`, and `installer/`.
- `protocol/` — Shared protocol contracts and interoperability fixtures.
- `scripts/` — Unified cross-platform PowerShell build, test, and packaging scripts.
- `docs/` — Architecture, protocol, security, and historical development records.
- `dist/` — Packaged distributable artifacts (`dist/android/`, `dist/windows/`, `dist/SHA256SUMS.txt`), excluded from Git tracking.
