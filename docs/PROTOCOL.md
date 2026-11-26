# Nexus Protocol Specification (v1)

This document defines the versioned JSON protocol shared by future Windows (.NET 11) and Android (Kotlin) Nexus applications. Language-independent test fixtures live in `protocol/fixtures/`.

> **Scope Note (Subphase 3A):** This specification defines the protocol contract and planned discovery/pairing flows. The Phase 2 `prototype/` remains untouched until Subphase 3B+ begins.

---

## 1. Wire Format & JSON Envelope

All messages use UTF-8 JSON with **camelCase** property names (`JsonSerializerDefaults.Web` in .NET; matching `kotlinx.serialization` / `JSONObject` keys in Kotlin).

```json
{
  "v": 1,
  "type": "hello",
  "id": "msg-0001",
  "replyTo": null,
  "timestampUtc": "2026-11-25T15:30:00Z",
  "payload": {}
}
```

| Field | Required | Constraints | Purpose |
| :--- | :--- | :--- | :--- |
| `v` | Yes | Integer `>= 1` | Envelope schema version. |
| `type` | Yes | 1–64 chars | Message type identifier (e.g., `hello`, `welcome`, `error`, `ping`, `pong`, `auth.challenge`, `auth.response`, `pair.request`, `chat.message`). |
| `id` | Yes | 1–64 chars | Sender-generated unique message identifier for correlation and deduplication. |
| `replyTo` | No | 1–64 chars | Correlates a response (`welcome`, `error`, `pong`, `pair.ack`) to the triggering request's `id`. |
| `timestampUtc` | Yes | ISO-8601 UTC | Sender UTC timestamp. |
| `payload` | No | JSON object | Type-specific body. Unknown fields inside `payload` or the envelope MUST be ignored for forward compatibility. |

---

## 2. Protocol Version Negotiation

Both peers advertise `(protocolVersion, minProtocolVersion)` in `hello` and `welcome`:

1. Validate `1 <= minProtocolVersion <= protocolVersion` on both sides.
2. Compute `selectedVersion = min(local.protocolVersion, remote.protocolVersion)`.
3. If `selectedVersion >= local.minProtocolVersion` **and** `selectedVersion >= remote.minProtocolVersion`, the session proceeds using `selectedVersion` (returned in `welcome.payload.selectedVersion`).
4. Otherwise, the receiver replies with `error` (`code: "incompatible_version"`, `retryable: false`) and closes the connection.

---

## 3. Capability Negotiation (`hello` & `welcome`)

`hello` and `welcome` include a `capabilities` array (max 64 entries, each 1–64 chars, e.g., `["chat.v1", "heartbeat.v1"]`).

> **Security Rule:** Advertised capabilities express **feature compatibility only, never authorization**. Every sensitive feature must still pass cryptographic authentication and local per-device user permission/toggles before executing.

---

## 4. Heartbeat (`ping` & `pong`), Connection States & Error Codes

### Heartbeat (`ping` & `pong`)
- Clients send `ping` (`id` required, optional `payload`) after `hello`/`welcome` negotiation completes.
- Servers reply with `pong` echoing `replyTo = ping.id` and `payload` so the client can measure actual round-trip latency (`performance.now()` or monotonic clock).
- Sending `ping` before `hello`/`welcome` completes is an invalid state transition and is rejected with `forbidden`.

### Connection States (`ConnectionState`)
`Disconnected` → `Discovering` → `Connecting` → `PinningVerified` → `Authenticating` → `PairedReady` (or `Reconnecting` / `Revoked` / `Failed`).

### Standardized Error Codes
`incompatible_version`, `invalid_envelope`, `unauthorized`, `forbidden`, `rate_limited`, `pairing_expired`, `pairing_rejected`, `unsupported_type`, `payload_too_large`, `internal_error`.

---

## 5. Pairing State Machine & Failure Recovery

Pairing runs only over a **pinned TLS (`https://` / `wss://`)** channel established from an out-of-band QR code:

```text
[Windows Host]                                  [Android Joiner]
  |-- User opens Pair QR (2-min TTL, secret S)      |
  |                                                 |-- Scans QR (gets tlsCertSha256, S, hostDeviceId)
  | <--------- pair.request (deviceId, pubKey, HMAC(S, ...)) ---|
  |-- Validates S, rate limit, prompts user         |
  | ---------- pair.challenge (nonce) ------------> |
  | <--------- pair.commit (sig(nonce)) ----------- |
  |-- Writes Pending -> Trusted in SQLite           |
  | ---------- pair.ack --------------------------> |-- Writes host to EncryptedPrefs/Keystore
```

### Crash, Disconnect, Retry & Rollback Rules
Distributed commits are **not** automatically atomic—a crash or Wi-Fi drop can occur between `pair.commit` and `pair.ack`:
- **Host crash before storing:** `pair.ack` is never sent. Joiner times out, rolls back any temporary state, and can retry within the QR TTL (until `pair.ack` is issued, the host marks the pairing session `InProgress` rather than consumed).
- **Drop after Host stores, before Joiner receives `pair.ack`:** Joiner has not committed yet, while Host has stored Joiner's `deviceId`. On retry with the same `pairingId` within TTL (or on next `auth.challenge` from that `deviceId`), Host recognizes the already-committed `deviceId` + `publicKey` and re-sends `pair.ack` (idempotent commit) or allows normal auth; if the user cancels on Host, Host rolls back the unacknowledged pending entry.
- **Explicit Abort (`pair.abort`):** Either side rejecting or cancelling sends `pair.abort` and immediately discards all unstored pairing state.

---

## 6. Planned mDNS / DNS-SD Discovery Architecture (Subphase 3D)

- **Service Type:** `_nexus._tcp.local.`
- **TXT Records (non-sensitive metadata only):** `v=1`, `id=<deviceId>`, `name=<deviceName>`. Never publish tokens, secrets, or keys in mDNS TXT records.
- **IPv4 and IPv6 Handling:**
  - Prefer private/link-local IPv4 (`10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`) and valid link-local/ULA IPv6 (`fe80::/10` with scope/interface awareness, `fd00::/8`).
  - Reject public/global internet IP addresses from mDNS responses to prevent off-LAN redirection.
  - Attempt connection to the primary address with fast fallback across resolved addresses.
- **Zero Implicit Trust:** Discovery data and resolved IP addresses are **untrusted** until TLS certificate pinning (`tlsCertSha256`) and cryptographic challenge-response authentication succeed.

---

## 7. Planned Android Permissions (By OS / Target SDK)

Nexus requests **only** permissions required for implemented features:

| Feature / Phase | Permission | OS / Target SDK Notes |
| :--- | :--- | :--- |
| Network & TLS (3B/3C) | `INTERNET`, `ACCESS_NETWORK_STATE` | Normal permissions; granted at install. |
| QR Pairing (3C) | `CAMERA` | Runtime permission; requested only when user opens QR scanner. |
| mDNS Discovery (3D) | `CHANGE_WIFI_MULTICAST_STATE` | Needed for `WifiManager.MulticastLock` / `NsdManager` on Wi-Fi. |
| Local Network (Android 17+ / API 37+) | `ACCESS_LOCAL_NETWORK` | Runtime prompt on Android 17+ for LAN peer communication. |
| Background Reconnect (Deferred to Phase 4) | `FOREGROUND_SERVICE`, `FOREGROUND_SERVICE_CONNECTED_DEVICE`, `POST_NOTIFICATIONS` | **Not** requested in Phase 3 minimal test client; added in Phase 4 when persistent background service is introduced. |
