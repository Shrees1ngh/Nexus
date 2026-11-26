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
