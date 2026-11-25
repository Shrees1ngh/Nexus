# Nexus Architecture

## Phase 1: Minimal Communication Prototype

Phase 1 validates basic HTTP + JSON communication between a Windows host and an Android browser over a local Wi-Fi network without introducing native client apps, databases, or external dependencies.

### High-Level Flow

```text
+-------------------------+       HTTP + JSON        +-------------------------------+
|  Browser UI (Windows /  | <----------------------> |  ASP.NET Core Minimal Server  |
|  Android Phone)         |   Same-Origin / LAN      |  (.NET 11)                    |
+-------------------------+                          +-------------------------------+
                                                       |-- Startup Token (RAM)
                                                       |-- Message Store (RAM, max 100)
```

### Components

1. **ASP.NET Core Server (`prototype/Program.cs`)**
   - Uses `Microsoft.AspNetCore.Builder` Minimal APIs.
   - Binds to `http://localhost:5000` by default unless overridden with `--urls`.
   - Generates a **192-bit (24-byte)** cryptographically random access token on every startup using `RandomNumberGenerator`, encoded as a 48-character hexadecimal string. The token is printed only to the server console and never returned by any API endpoint.
   - Enforces a **16 KB (`16,384` bytes)** maximum request body size in Kestrel, returning `413 Payload Too Large` for oversized payloads.
   - Does **not** configure permissive CORS (`AllowAnyOrigin`), because the browser UI is served directly by the same server.

2. **In-Memory Message Store**
   - Stores up to **100** recent messages in a thread-safe queue/list protected by a lock.
   - When the 101st message arrives, the oldest message is removed (FIFO).
   - No disk persistence: restarting the server clears all messages and invalidates the old token.

3. **HTTP API Endpoints**

| Method | Path | Auth Required | Purpose |
| :--- | :--- | :--- | :--- |
| `GET` | `/` | No | Serves `wwwroot/index.html` (the browser interface). |
| `GET` | `/api/status` | No | Minimal reachability check (`{ "status": "running", "service": "Nexus Prototype" }`). |
| `GET` | `/api/status/details` | Yes (`X-Nexus-Token`) | Detailed server info: uptime, start time (UTC), message count, and capacity limit. |
| `GET` | `/api/messages` | Yes (`X-Nexus-Token`) | Returns the current list of in-memory messages. |
| `POST` | `/api/messages` | Yes (`X-Nexus-Token`) | Validates and stores a new message (`sender` ≤ 50 chars, `text` ≤ 2,000 chars). |

### Authentication & Identity Model (Phase 1)

- **Access Token:** Sent via the `X-Nexus-Token` HTTP request header. Compared using constant-time comparison (`CryptographicOperations.FixedTimeEquals`) to avoid timing leaks.
- **Self-Declared Sender Names:** The `sender` field in `POST /api/messages` is plain text chosen by the user in the browser. It is **not** a verified device identity. Cryptographic device identity and pairing will be introduced in a future phase.

### Browser UI (`prototype/wwwroot/index.html`)

- Pure HTML, CSS, and vanilla JavaScript.
- Separates **Server Reachability** (Online / Unreachable) from **Authentication State** (Not Authenticated / Authenticated / Invalid Token or Server Restarted).
- Renders all user-provided fields (`sender`, `text`, `timestamp`) strictly via `textContent` to prevent HTML and JavaScript injection (XSS).

### Known Phase 1 Limitations & Roadmap Alignment

- Plain HTTP only (TLS encryption and authenticated device pairing with SQLite are planned for **Phase 3**).
- HTTP polling every 2.5 seconds instead of WebSockets (WebSockets and mDNS discovery are planned for **Phase 2**).
- Browser-only UI (native Windows WPF and Android Jetpack Compose apps are planned for **Phase 4**).
- Ephemeral RAM-only storage and single shared startup token.

See [Roadmap](ROADMAP.md) for the full phased plan.
