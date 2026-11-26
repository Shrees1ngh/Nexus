# Nexus Architecture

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

### Subphase 3B — Encrypted Host (`src/Nexus.Host/`)

- **Transport:** Kestrel configured for **HTTPS and `wss://` only** (`SslProtocols.Tls12 | SslProtocols.Tls13`); any `http://` URL fails closed at startup. Defaults to `https://127.0.0.1:5443`.
- **Certificate Identity & DPAPI (`CertificateManager.cs`):** Generates an ECDSA P-256 server certificate (`Server Authentication` EKU, `DigitalSignature` key usage, non-CA) and persists it atomically outside the repo (`%LocalAppData%\Nexus\host-cert.dpapi`) using Windows DPAPI (`CurrentUser`) and user-only ACLs. Fails closed on corruption, decryption failure, or expiry.
- **Pinned Leaf Validation (`PinnedCertificateValidator.cs`):** Validates exact SHA-256 leaf fingerprint + validity window + ECDSA P-256 server profile; tolerates self-signed chain/hostname mismatches only under explicit exact-pin trust, enabling resilience across changing LAN DHCP IP addresses (unlike CA-based hostname validation).
- **WSS Handler (`SecureWebSocketHandler.cs`):** Integrates `Nexus.Core` `hello`/`welcome` negotiation, enforces an atomic 16-connection cap, 5s hello timeout, 60s idle timeout, 16 KB complete message limit, and blocks protected operations until Subphase 3C authentication is implemented.

See [Roadmap](ROADMAP.md) for the full phased plan, [Protocol Specification](PROTOCOL.md) for the Phase 3+ v1 JSON contract, [Threat Model](THREAT_MODEL.md) for the security architecture, and [Reference Projects](REFERENCE_PROJECTS.md) for architectural comparisons.
