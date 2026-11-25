# Reference Projects Analysis — NectarLink & TwinDesk

This document records architectural findings from inspecting two open-source cross-device ecosystems (`thtbee/nectarlink` and `InukaAsith/TwinDesk`) and compares their approaches against the **Project Nexus Phase 3** plan.

> **Important:** No source code was copied from either repository. Nexus retains its planned technology stack (C# / .NET 11 / WPF on Windows; Kotlin / Jetpack Compose on Android; HTTP/WebSockets + JSON + mDNS + TLS).

---

## 1. Repository Overviews & Licenses

| Attribute | NectarLink (`thtbee/nectarlink`) | TwinDesk (`InukaAsith/TwinDesk`) |
| :--- | :--- | :--- |
| **Core Stack** | Shared Rust core (`core/nectarlink-core`, `core/nectarlink-protocol`) + UniFFI (`nectarlink-ffi`), Qt Quick / QML desktop (`desktop/app`), Kotlin / Compose Android (`android/`) | Electron / Node.js desktop (`windows/`, `mac/`, `linux/`, `shared/`), C# / WinForms native Windows helper (`windows-helper/`), Rust UDP input/file engine (`native/`), Kotlin Android (`android/`), Swift iOS (`ios/`), Web (`web/`) |
| **Licenses** | Multi-license (`LICENSE`): Desktop, Android, and CLI under `GPL-3.0-or-later` (+ App Store exception); Core libraries under `MPL-2.0`; Docs/Protocol under `CC-BY-4.0` | `GPL-3.0` (`LICENSE`) |
| **Key Dependencies** | `iroh` 1.3 (QUIC), `iroh-mdns-address-lookup` 0.6, `ciborium` (CBOR), `rusqlite` 0.43, `qrcode`, `windows` 0.62, `uniffi` 0.32 (`Cargo.toml`) | `ws` 8.18, `electron` 44 (`windows/package.json`), `OkHttp` on Android (`Link.kt`), `tdfast` Rust C-ABI lane (`native/`) |

**Licensing takeaway for Nexus:** Studying public architectural ideas is safe, but **do not copy GPL-3.0 or MPL-2.0 source code** into Nexus. Implement Nexus's C# and Kotlin modules cleanly from scratch.

---

## 2. Deep-Dive Architectural Findings (With Exact Source References)

### A. Device Discovery & Connection Establishment
- **NectarLink:** Uses `iroh` (QUIC) with `iroh-mdns-address-lookup` for LAN discovery, plus optional hole punching and relays (`docs/adr/0003-iroh-transport.md`, `core/nectarlink-core/src/session.rs`). Explicitly validates LAN/tailnet IPs (`is_lan_ip`, `is_lan_peer_ip` in `session.rs:65-84`).
- **TwinDesk:** Uses custom UDP broadcast beacons on port `47801` and WSS on TCP `47800` (`docs/protocol.md:17-19`, `android/.../Discovery.kt`). Noticeably, `Discovery.kt:71-90` isolates socket reading from packet handling on a dedicated single-thread worker with a `5000ms` stuck-handler watchdog so a slow handler never drops incoming beacons. Also notes that holding Android's `WifiManager.MulticastLock` with the screen off drains battery (`Discovery.kt:6-8`).

### B. QR Pairing & Cryptographic Device Identity
- **NectarLink (`core/nectarlink-core/src/pairing.rs`, `docs/SECURITY-REVIEW.md:27-44`):**
  - Persistent Ed25519 keypair per install (`identity.key` with magic header `NLK1`, `identity.rs:15-16`).
  - Uses separate ALPNs for pairing (`nectarlink-pair/0`) vs. paired sessions (`nectarlink/0`) (`nectarlink-protocol/src/lib.rs:24-26`).
  - QR pairing uses a **128-bit one-time secret** (`SECRET_LEN`), **5-minute TTL** (`PAIRING_TTL`), max **5 failed attempts** (`MAX_FAILED_ATTEMPTS`), and mutual HMAC proof (`HMAC-SHA256(S, "nectarlink-pair-v0" || joining_id || host_id)`) verified in constant time.
  - Both flows end with an explicit commit handshake (`pair.done` → host stores & closes with `CLOSE_PAIRED` → initiator stores only on seeing `CLOSE_PAIRED`) so pairing is never half-stored on only one device (`pairing.rs:10-14`).
- **TwinDesk (`docs/guide/privacy-and-security.md:31-36`, `Link.kt:31-41`):**
  - Supports QR pairing (no 6-digit compare needed) and nearby pairing (6-digit code neither side can choose), with 5-attempt / 10-minute lockout.

### C. TLS Certificate Verification & Secure Storage
- **NectarLink (`core/nectarlink-core/src/identity.rs`, `docs/SECURITY-REVIEW.md:42`):**
  - `KeyProtector` trait (`id`, `protect`, `unprotect`) abstracts OS sealing: **Windows DPAPI**, **macOS Keychain (AES-256-GCM)**, and **Android Keystore (AES-256-GCM)**. Refuses unsealed `PlainKeyProtector` keys on Windows so a dropped plaintext key cannot hijack an identity (`identity.rs:71-74`).
  - **SQLite** (`rusqlite`) with `secure_delete` enabled for paired peers and sealed queued items.
- **TwinDesk (`docs/protocol.md:17`, `android/.../Link.kt`):**
  - Every session is `wss://` over TLS pinned to the paired device's certificate fingerprint (`fp` in `Discovery.kt:42`, `Link.kt:2`) via `OkHttp` + custom `X509TrustManager`.

### D. Protocol Versioning & Capability Negotiation
- **NectarLink (`nectarlink-protocol/src/lib.rs:28-42`, `envelope.rs:13-22`, `docs/architecture/capabilities.md`):**
  - `negotiate_version(local, remote)` picks `min(local_proto, remote_proto)` if `>=` both `min` versions, otherwise rejects.
  - Compact envelope `{ t, id?, re?, b? }` over CBOR (`docs/adr/0004-cbor-wire-format.md`); unknown fields are ignored and unknown types return `Unsupported` (`envelope.rs:112-120`).
  - Centralized **Capability Matrix** (`features.rs`, `capabilities.md`) evaluates `Available | Partial | Locked | Unsupported` from both peers' `hello.caps` + per-device toggles.
- **TwinDesk (`docs/protocol.md:1-21`):**
  - JSON control messages (`shared/protocol.js`) with `hello` / `welcome` capability negotiation (`il`, `fx2`, `crossingModifierV1`). Unknown fields are ignored for forward compatibility.

### E. Heartbeats & Automatic Reconnection
- **NectarLink (`core/nectarlink-core/src/session.rs:32-50`):**
  - **Evidence-based heartbeat:** Tracks whether *any* packet (including transport keepalives) arrived in `EVIDENCE_WINDOW` (7s). Only probes with an app `ping` (`3000ms` timeout + `1500ms` retry) when the link has been silent, avoiding redundant traffic on active links.
- **TwinDesk (`docs/protocol.md:23-40`, `Link.kt:25-29`):**
  - **Quiet Links:** Pings every `1s` (`8s` timeout) when active, but switches to `5 min` pings (`11 min` timeout) when both sides send `idle {on: true}` so mobile radios/batteries can sleep.

### F. Separation of Control, File Transfers & Media Streams
- **NectarLink:** Uses QUIC stream multiplexing (`open_bi()` per subsystem in `session.rs`, `transfer.rs`, `mirror.rs`, `call_audio.rs`, `continuity_camera.rs`) so large file transfers or video never head-of-line block control messages.
- **TwinDesk (`docs/protocol.md:58-150`):** Explicitly documents TCP head-of-line blocking on Wi-Fi (`20–300ms` stalls) when pointer moves share a TCP stream with file chunks. Solves this by splitting into:
  1. `wss://` (TCP `47800`) for control JSON,
  2. `fx2` separate HTTPS server for parallel range file transfers, and
  3. `tdv2` (`native/tdfast`) encrypted UDP lane (AES-256-GCM + HKDF-SHA256 + replay window) for low-latency input.

### G. Android Permissions & Background Execution
- **Both projects** (`nectarlink/android/app/src/main/AndroidManifest.xml`, `twindesk/android/app/src/main/AndroidManifest.xml`):
  - Declare `ACCESS_LOCAL_NETWORK` (Android 17+), `CHANGE_WIFI_MULTICAST_STATE` (mDNS/multicast), `FOREGROUND_SERVICE` + `FOREGROUND_SERVICE_CONNECTED_DEVICE` (persistent background link), `REQUEST_IGNORE_BATTERY_OPTIMIZATIONS`, and `CompanionDeviceManager` (`REQUEST_COMPANION_RUN_IN_BACKGROUND`, `REQUEST_OBSERVE_COMPANION_DEVICE_PRESENCE`).
  - Gate sensitive permissions (SMS, Calls, Media, Usage Stats, Accessibility) behind explicit per-feature opt-in rather than requesting them at install.

### H. Native Windows Integration Using C#
- **TwinDesk (`windows-helper/src/Program.cs`, `Activity.cs`, `ClipWatch.cs`, `Notifs.cs`, `Display.cs`):**
  - Demonstrates clean, zero-Electron-bloat C# Windows integration: WinForms message loop (`invoker`), `SustainedLowLatency` GC mode (`Program.cs:56`), `SetProcessDpiAwarenessContext` (Per-Monitor v2), `UIAutomation` (`System.Windows.Automation` in `Activity.cs:19`) for browser URL reading, and P/Invoke Win32 hooks (`user32.dll`, `kernel32.dll`).
  - Communicates over JSON-lines stdin/stdout with dedicated reader/writer threads (`BlockingCollection<string>` outbox).

### I. Workspace Handoff & TwinDesk's ReZume
- **TwinDesk ReZume (`docs/rezume.md`, `shared/rezume.js`, `android/.../Rezume.kt`, `windows-helper/src/Activity.cs`):**
  - Detects the active foreground item on a `1500ms` poll / window-change watch, waits `2500ms` stability (`STABLE_MS`) before offering (`rz.offer`), and only reads activity when ReZume is toggled on.
  - **Browser tabs:** Reads address bar via UI Automation on Windows (`Activity.cs`), Accessibility view ID on Android (`Rezume.kt`), and restricts opened links strictly to `http:` / `https:` (`rezume.js:69-75`).
  - **Documents:** Never leaks full local file paths in offers (only filename + size); supports Preview (temp cache copy) or Edit-in-place (WebDAV over pinned TLS).
- **NectarLink Handoff (`core/nectarlink-core/src/handoff.rs`):**
  - Focuses on structured link/media handoff (`WebLink`, `VideoLink` with parsed timestamps, `MapLocation` `geo:` URIs) and an allowlist of safe non-executable document extensions (`SAFE_HANDOFF_EXTENSIONS`, explicitly excluding `.svg` because it can carry script, `handoff.rs:33-39`).

### J. Automated Testing & Security Architecture
- **NectarLink:** `384` Rust unit/integration tests (`#[test]`) covering protocol compatibility (`ignores_unknown_fields`), version negotiation, path traversal (`is_valid_storage_path`), and pairing state machines; plus a candid `docs/SECURITY-REVIEW.md` listing every attack surface and explicit non-protections.
- **TwinDesk:** Over `170` standalone Node.js regression test scripts (`shared/test/*.js`), golden vector tests (`inputlane-vectors.json` shared between JS and Rust), and C# unit tests (`windows-helper/test/*.cs`).

---

## 3. Comparison With Nexus Phase 3 Plan & Recommendations

| Topic | Nexus Phase 3 Plan | Reference Insight | Recommendation for Nexus |
| :--- | :--- | :--- | :--- |
| **Protocol & Versioning** | JSON envelope (`v: 1`) | NectarLink `negotiate_version(local, remote)` + `Unknown` field tolerance; TwinDesk `hello`/`welcome` | **Adopt now (3A):** Add `(protocolVersion, minProtocolVersion)` negotiation and `capabilities` list to `hello`/`welcome`. Keep JSON (skip CBOR to avoid extra complexity in Phase 3). |
| **Pairing & Trust** | QR with `tlsCertSha256` + 256-bit `pairingSecret` + 2-min TTL | NectarLink atomic commit (`pair.done` / `CLOSE_PAIRED`), 5-attempt lockout, and `PlainKeyProtector` refusal on Windows | **Adopt now (3C):** Add 5-attempt lockout, explicit `pair.done` commit confirmation so half-paired state cannot occur, and strict DPAPI/Keystore enforcement. |
| **Discovery** | mDNS (`_nexus._tcp.local.`) | TwinDesk `Discovery.kt` worker isolation; NectarLink `is_lan_ip` filter | **Adopt now (3D):** Isolate mDNS callback processing onto a worker queue and validate resolved IPs are local/private LAN addresses before dialing. |
| **Heartbeat & Reconnect** | Fixed `ping`/`pong` + exponential backoff | NectarLink evidence-based heartbeat; TwinDesk Quiet Links (`idle`) | **Adopt partially (3B/3E):** Keep simple `ping`/`pong` in Phase 3; **Defer** Quiet Links (`idle` state) until Phase 4 native Android background service. |
| **Stream Separation** | Single `wss://` control + HTTP `/api/messages` | Both projects separate bulk file/media transfers from control/input | **Defer to Phase 5:** Keep Phase 3 focused on `wss://` control/messaging + HTTPS API; separate bulk file/media streams when file transfer begins. |
| **Android Permissions** | Minimal test client | Both apps gate permissions per-feature and use `FOREGROUND_SERVICE_CONNECTED_DEVICE` + `ACCESS_LOCAL_NETWORK` | **Adopt now (3C/3D):** Request only `INTERNET`, `CAMERA` (QR), `CHANGE_WIFI_MULTICAST_STATE`, and `ACCESS_LOCAL_NETWORK` in the Phase 3 test app. **Defer** background/companion permissions to Phase 4. |
| **Workspace Handoff (ReZume)** | Long-term feature (Phase 5+) | TwinDesk `Activity.cs` (UI Automation + `http/https` filter) & NectarLink `SAFE_HANDOFF_EXTENSIONS` | **Defer to Phase 5+:** Adopt `http`/`https`-only URL filtering and safe-extension allowlists when implementing Workspace Handoff. |
| **Unnecessary for Nexus** | — | Custom UDP input lane (`tdfast`), Rust FFI bridge, iOS/Anisette, Electron | **Do not adopt:** Nexus uses native C#/.NET 11 on Windows and Kotlin on Android directly without Rust FFI or Electron. |

---

## 4. Concrete Improvements to Apply to the Nexus Phase 3 Plan

1. **Subphase 3A:** Include `minProtocolVersion` negotiation and a `capabilities` array in the `hello`/`welcome` handshake (inspired by NectarLink's `negotiate_version`).
2. **Subphase 3C:** Add a **5-failed-attempt lockout** on pairing sessions and an **explicit two-step commit** (`pair.done` → close with `Paired`) so neither device saves a partial pairing if the network drops mid-ceremony.
3. **Subphase 3D:** Validate discovered mDNS IP addresses against private/link-local LAN ranges before dialing, and process mDNS events off the socket/main thread.
4. **Subphase 3F:** Maintain a concise `docs/SECURITY-REVIEW.md` alongside automated negative tests (wrong cert fingerprint, replay nonce, half-paired abort, revoked device) modeled on NectarLink's honest threat-surface review.
