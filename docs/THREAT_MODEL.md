# Nexus Threat Model & Security Architecture (Phase 3)

This document defines the security architecture for Project Nexus Phase 3+. It addresses impersonation, replay attacks, man-in-the-middle (MITM) attacks, unauthorized pairing, denial-of-service lockouts, and credential theft.

---

## 1. Device Identity Algorithm

- **Algorithm:** **ECDSA P-256** (`NIST P-256` / `secp256r1`) with SHA-256 signatures.
- **Why ECDSA P-256:** Natively supported by both Windows CNG / .NET `ECDsa` and hardware-backed **Android Keystore** (`KeyProperties.KEY_ALGORITHM_EC`, `ECGenParameterSpec("secp256r1")`) without external cryptographic libraries.
- **Device ID:** Derived deterministically from the SHA-256 hash of the device's SubjectPublicKeyInfo (SPKI) public key bytes (e.g., hex/base32 prefix), ensuring `deviceId` is cryptographically bound to the public key.

---

## 2. TLS Certificate Trust & Pinning (No Validation Bypass)

- **Mandatory Encryption:** Phase 3 host listens **only on HTTPS and `wss://`** (TLS 1.2 / 1.3). Plain `http://` and `ws://` are disabled; silent downgrade is forbidden.
- **Certificate Generation:** On first run, the Windows host generates a self-signed ECDSA P-256 TLS server certificate and stores it encrypted at rest. Its SHA-256 fingerprint (`tlsCertSha256`) is included in the pairing QR code.
- **Strict Certificate Pinning:** Clients **never** disable TLS validation (`return true` / `TrustAllCerts`). Instead, the client's `X509TrustManager` / `RemoteCertificateValidationCallback` verifies:
  1. A valid X.509 certificate is presented during the TLS handshake, **and**
  2. The certificate's exact SHA-256 fingerprint matches the `tlsCertSha256` pinned during QR pairing.
  Any mismatch immediately aborts the TLS handshake (blocking MITM attacks).

---

## 3. Challenge-Response Authentication & Replay Protection

Every `wss://` session after pairing must pass mutual challenge-response authentication before any protected data is exchanged:
1. Server generates a fresh **256-bit (32-byte) cryptographically random nonce** (`RandomNumberGenerator`) with a short expiry (e.g., 30 seconds) and sends `auth.challenge`.
2. Client signs `(nonce || serverDeviceId || clientDeviceId || timestampUtc)` using its private key inside Android Keystore / Windows DPAPI and returns `auth.response`.
3. Server verifies the signature against the stored `publicKey` for `clientDeviceId` in SQLite, checks nonce freshness (single-use, marked consumed immediately), and confirms the device is not revoked.
4. **Replay Protection:** Nonces are single-use and bound to both `serverDeviceId` and `clientDeviceId`. Replaying a captured `auth.response` fails immediately.

---

## 4. QR Pairing Security & Anti-Lockout Rate Limiting

- **Single-Use Expiring Secrets:** QR pairing generates a 256-bit random `pairingSecret` with a **2-minute TTL** and requires explicit user approval on the Windows host ("Pair New Device" window).
- **Preventing Permanent DoS Lockout:**
  An unauthenticated attacker on the same Wi-Fi must **not** be able to permanently lock out the legitimate user by intentionally sending wrong guesses:
  - Failed attempts are tracked **per source IP** (and per connection) with exponential backoff (e.g., 1s, 2s, 4s, 8s) and a temporary per-IP cooldown (e.g., 60s after 5 failures).
  - The legitimate user can always click **"Generate New QR"** on the Windows host to mint a fresh `pairingId` + `pairingSecret` and immediately pair their phone, unaffected by another IP's cooldown.

---

## 5. Credential Protection at Rest

- **Windows:** Host identity private key and TLS `.pfx` private key are encrypted using **Windows DPAPI** (`ProtectedData.Protect` with `DataProtectionScope.CurrentUser`). Unsealed plaintext key files are refused on Windows. Trusted peer public keys and metadata are stored in local SQLite (`Microsoft.Data.Sqlite`).
- **Android:** Client ECDSA P-256 private key is generated inside **Android Keystore** (`setIsStrongBoxBacked` if available, with safe TEE fallback, non-exportable). Paired host metadata (`hostDeviceId`, `tlsCertSha256`, `hostPublicKey`) is stored in app-private `filesDir` encrypted with **Android Keystore AES-256-GCM** (unique 12-byte IVs, atomic writes, backup exclusions).

---

## 6. Local Discovery Privacy & Zero-Trust Boundaries (Subphase 3D)

- **Localhost Default:** `Nexus.Host` binds to `127.0.0.1` by default and does not advertise mDNS unless explicitly started on a LAN interface (e.g., `--lan` or `--urls`).
- **LAN Visibility:** When `--lan` or a LAN listener is active, `_nexus._tcp.local.` broadcasts `v=1`, `id=<hostDeviceId>`, and `name=<hostName>` to the local network. Pairing secrets, tokens, and public/private keys are never advertised.
- **Untrusted Discovery:** Spoofed mDNS advertisements cannot replace stored `tlsCertSha256` pins or `hostPublicKey` records, and non-LAN/public IP addresses are rejected before dialing. If a spoofed discovered endpoint fails certificate pinning, the client falls back to stored endpoints rather than trusting the advertisement, while stored-endpoint pin failures, revocations, and `unauthorized` rejections terminate retries immediately.
- **Desktop & CLI Coexistence (Phase 4A):** `RuntimeOwnershipGuard` scopes a named `Mutex` to the current Windows user and data directory so `Nexus.Desktop` and `Nexus.Host` cannot concurrently mutate `nexus.db`, DPAPI keys, or pairing state. Desktop QR codes are rendered strictly in memory without touching disk, and no local HTTP/LAN management endpoints are exposed.

---

## 6. Device Revocation & Certificate Renewal

- **Device Revocation:** Unpairing a device removes/revokes its `deviceId` in the host's SQLite `TrustedDevices` table and immediately terminates any active `wss://` connection for that `deviceId`. Future `auth.challenge` attempts fail with `forbidden` / `revoked`.
- **Certificate Renewal (Rotation):**
  - If the Windows host's TLS certificate approaches expiry or is rotated by the user, the host can announce the **next** certificate fingerprint (`nextTlsCertSha256`) signed by its persistent **Device Identity Key** (`hostIdentityKey`) over an already-authenticated `wss://` session (or the user can re-pin via a quick QR scan).
  - Clients verify the signature using the trusted `hostPublicKey` before updating the pinned `tlsCertSha256`—ensuring an attacker cannot inject a rogue certificate during renewal.
