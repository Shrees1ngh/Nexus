# AGENTS.md — Persistent Engineering Instructions for Project Nexus

## Project Identity

Nexus is a brand-independent, privacy-focused ecosystem connecting Windows and Android devices.
The project is built incrementally with beginner-friendly explanations.

## Planned Technology Stack

- **Windows:** C#, .NET (`net11.0` / `net11.0-windows`), WPF (`src/Nexus.Desktop/`, `System.Windows.Forms.NotifyIcon` tray) + shared `Nexus.Runtime`, Inno Setup 6 (`installer/Nexus.Desktop.iss`)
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

## Phase 1 & Phase 2 Constraints

- Minimal ASP.NET Core web server using .NET 11 in `prototype/` (`Program.cs`, `WebSocketHub.cs`).
- Browser-based UI served from `prototype/wwwroot/index.html` using safe DOM methods (`textContent`, never `innerHTML` for user-supplied data).
- Bind to `localhost` by default; for trusted LAN testing, bind to the specific local Wi-Fi IPv4 address rather than `0.0.0.0`.
- Unauthenticated `/api/status` returns minimal reachability info only; require `X-Nexus-Token` header for detailed status and messages.
- WebSocket `/ws` authenticates via first JSON frame (never URL query strings), validates complete `Origin` (scheme, host, port), enforces a 5s auth timeout, 4 KB incoming message limit (including fragments), and 16 max connections atomically.
- No unrestricted CORS.
- Temporary in-memory storage capped at 100 messages; sender names capped at 50 characters; message text capped at 2,000 characters; HTTP request body capped at 16 KB.
