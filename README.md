# Project Nexus

Nexus is a brand-independent, privacy-focused ecosystem designed to connect Windows and Android devices on a local network.

## Current Status: Phase 3 in Progress — Subphase 3D Verified; Subphase 3E Implemented

- **Phase 1 & Phase 2 (`prototype/`):** Preserved and verified (HTTP + WebSocket prototype).
- **Subphase 3A & 3B (`src/Nexus.Core/`, `src/Nexus.Host/`):** Versioned camelCase JSON protocol, HTTPS/`wss://`-only transport, DPAPI-protected ECDSA P-256 certificates, and exact SHA-256 pinning.
- **Subphase 3C & 3D (`src/Nexus.Host/`, `android/`):** Persistent ECDSA P-256 identities, QR pairing, session-bound challenge-response authentication, and mDNS discovery (`_nexus._tcp.local.`) physically verified on Windows and Android.
- **Subphase 3E (Implemented — Pending Physical Verification):** Foreground auto-connect to a preferred host, bounded exponential backoff with jitter, 15s/10s `ping`/`pong` heartbeat, generation-guarded single-session ownership, and supervised Windows `--lan` listener rebinding.

### Running `Nexus.Host` (Phase 3)

- **Default (localhost-only, mDNS inactive):**
  ```powershell
  dotnet run --project c:\Projects\Nexus\src\Nexus.Host\Nexus.Host.csproj
  ```
- **Explicit LAN mode (binds only to active non-virtual private LAN IPv4s and advertises `_nexus._tcp.local.`):**
  ```powershell
  dotnet run --project c:\Projects\Nexus\src\Nexus.Host\Nexus.Host.csproj -- --lan
  ```

> **Important Security Notice:**
> Phase 2 uses **unencrypted HTTP and `ws://`** for local experimentation.
> - Do **not** expose this server to the public internet.
> - Do **not** send passwords, personal data, or sensitive information.
> - Sender names are **self-declared** and do not represent verified device identities.

## Project Structure

```text
Nexus/
├── prototype/          # Phase 1 ASP.NET Core minimal web server & browser UI
├── docs/               # Architecture, roadmap, and development log
├── AGENTS.md           # Persistent engineering rules
├── README.md           # Project overview and usage instructions
└── .gitignore          # Git ignore rules
```

## Prerequisites

- [.NET 11 SDK](https://dotnet.microsoft.com/) (`11.0.100` verified)
- Windows PC and Android phone on the **same trusted Wi-Fi network** (for cross-device testing)

## Running Locally (Default: `localhost` only)

By default, the server binds **only to `localhost`** (`http://localhost:5000`), so no other device on the network can reach it.

```powershell
cd c:\Projects\Nexus\prototype
dotnet run
```

When the server starts, it generates a **temporary random access token** and prints it in the terminal. Copy that token and paste it into the browser UI at `http://localhost:5000`.

## Trusted LAN Testing (Windows PC + Android Phone)

To test from your Android phone on the same trusted Wi-Fi network, bind the server to your PC's **specific local Wi-Fi IPv4 address** (avoid binding to `0.0.0.0` / all interfaces).

1. **Find your Windows Wi-Fi IPv4 address:**
   ```powershell
   Get-NetIPAddress -AddressFamily IPv4 -InterfaceAlias "*Wi-Fi*" | Select-Object IPAddress
   ```
   *(Or run `ipconfig` and look for `IPv4 Address` under your Wireless LAN adapter, e.g. `192.168.1.42`.)*

2. **Start the server bound to that specific IP:**
   ```powershell
   cd c:\Projects\Nexus\prototype
   dotnet run --urls "http://192.168.1.42:5000"
   ```
   *(Replace `192.168.1.42` with your actual Wi-Fi IPv4 address.)*

3. **Allow local access in Windows Firewall (if prompted):**
   Windows Defender Firewall may ask whether to allow `Nexus.Prototype` on your **Private** (home/trusted) network. Allow only on Private networks—never Public networks.

4. **Open on your Android phone:**
   Open Chrome (or any browser) on your Android phone and navigate to:
   ```text
   http://192.168.1.42:5000
   ```
   Enter the temporary access token shown in your Windows terminal, choose a sender name (e.g., `Android Phone`), and exchange messages with your Windows browser.

5. **Stop the server** when finished by pressing `Ctrl + C` in the terminal. All in-memory messages and the temporary token are discarded immediately.

## Documentation

- [Architecture](docs/ARCHITECTURE.md)
- [Roadmap](docs/ROADMAP.md) — Phase 1 (prototype) → Phase 2 (WebSockets + mDNS) → Phase 3 (TLS + pairing + SQLite) → Phase 4 (native Windows/Android apps) → Phase 5+ (ecosystem features)
- [Development Log](docs/DEVELOPMENT_LOG.md)

## Automated Smoke Test

You can run the built-in PowerShell smoke test to verify API endpoints, auth, input/body limits, storage cap, and server restarts:

```powershell
pwsh -File c:\Projects\Nexus\prototype\smoke-test.ps1
```
*(Or in Windows PowerShell: `powershell -ExecutionPolicy Bypass -File c:\Projects\Nexus\prototype\smoke-test.ps1`)*
