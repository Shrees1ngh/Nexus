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
