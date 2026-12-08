# Project Nexus

Nexus is a brand-independent, privacy-focused ecosystem designed to connect Windows and Android devices on a local network.

The desktop sidebar has Overview, My Devices, Files, and Settings. On Android, Home shows your PC and its connection action. Open **Files → Transfers** for the queue and **Files → History** for past transfers. Android supports system, light, and dark appearance.

## Implementation history

- **Phase 1 & Phase 2 (`prototype/`):** Preserved and verified (HTTP + WebSocket prototype).
- **Phase 3 (3A–3F — Verified):** Versioned camelCase JSON protocol, HTTPS/`wss://`-only transport, DPAPI + Android Keystore ECDSA P-256 identities, QR pairing, mDNS discovery (`_nexus._tcp.local.`), foreground auto-reconnect, and Subphase 3F security remediation (physically verified by user).
- **Phase 4A (`src/Nexus.Runtime/`, `src/Nexus.Desktop/` — Physically Verified):** Native Windows WPF (`.NET 11`, MVVM) desktop application sharing `Nexus.Runtime` with `Nexus.Host` CLI via `RuntimeOwnershipGuard`. User-reported physical verification passed across 9 checks (desktop launch, automatic authentication, bidirectional messaging, desktop-initiated ping, QR generation/cancellation, host shutdown, and application restart); dedicated physical fresh pairing approval, revocation, and cross-process ownership-conflict checks remain untested physically.
- **Phase 4B (`android/` — Physically Verified):** Native Android Material 3 / Jetpack Compose redesign matching `Nexus.Desktop`, with `NexusApplication` configuration-aware lifecycle coordination, non-blocking `NsdDiscoveryManager` / `QrScannerScreen`, and verified rotation stability across 25 JVM unit tests and 5 physical-device instrumentation tests.
- **Phase 4C (`android/` — Physically Verified):** Opt-in `"Keep connected in background"` mode backed by non-exported `connectedDevice` foreground service (`NexusConnectionService`), serialized `ConnectionLifecycleCoordinator`, silent ongoing notification (`Open Nexus` / `Disconnect`), and background discovery/recovery. Passed all 10 user-reported physical tests (minimization, screen lock, background messaging/ping, host restart, Wi-Fi recovery, notification disconnect, rotation, and idle connectivity).
- **Phase 4D (`src/Nexus.Desktop/`, `installer/` — Implemented, Lifecycle Refined):** Windows system tray (`NotifyIcon`), taskbar-visible normal minimize (`MinimizeToTray = false` default), close-to-tray with in-app modal (`HasSeenTrayNotice`), `ShutdownCoordinator`, per-user `HKCU\...\Run` startup registration, ACL-scoped `DesktopSingleInstance`, multi-res `nexus.ico`, self-contained `win-x64` Release publish, and Inno Setup 6 installer (`ProjectNexus-Setup-0.4.0-win-x64.exe`).
- **Phase 4E (`src/Nexus.Runtime/`, `android/` — Implemented, Pending Physical Verification):** Seamless companion connectivity: hotspot-aware discovery (`NsdDiscoveryManager` + rate-limited UDP port `5444` `HostAnnouncementBroadcaster`/`UdpDiscoveryListener`), `SystemEvents.PowerModeChanged` sleep/resume rebind, discovery-triggered auto-reconnect in `ConnectionLifecycleCoordinator`, Smart Connect-style quiet notification (`Nexus` / `<Host> is online` / `Disconnect`), optional `BlePresenceAdvertiser` + `NexusCompanionService` (`CompanionDeviceManager`), and opt-in `NexusBootReceiver`.

- **Phase 5 (5A–5E — Verified):** Authenticated HTTPS file transfers (`file.transfer.v1` / `file.transfer.v2`), SHA-256 verification, sequential queue, multi-file & folder sharing, Explorer `Send with Nexus`, Android `ShareActivity`, resumable checkpointed transfers, and bounded loopback benchmarks.
- **Phase 6 — Standard Smart Clipboard (`v0.6.0`–`v0.6.3`):**
  - Bidirectional plain text and rich HTML (`text/html` with plain-text fallback) clipboard sync (`clipboard.sync.v1`).
  - Automatic Windows-to-Android screenshot/image clipboard sync over silent, bounded HTTPS binary transfers (`25 MiB` max image, `64 MiB` private `ClipboardMediaCache`, 30-minute inactive TTL, explicit **Save to Gallery**), without ordinary File Sent/Received notifications or Gallery clutter. Android-to-Windows image/screenshot sharing uses the standard **Send** file-transfer workflow.
  - Windows `CF_HDROP` opt-in file clipboard copy, optional Windows `Win+V` history inclusion (cloud upload always disabled), Pause/Resume controls, and opt-in encrypted local clipboard history (DPAPI on Windows, Android Keystore AES-256-GCM on Android, disabled by default).
  - **Android Background Clipboard Limitations:** On Android 10+, background apps cannot read the system clipboard without window focus. Nexus uses standard Android public APIs only (no Shizuku, root, Wireless Debugging, Accessibility Service, or background polling). Manual sends work reliably from the app, the **Send clipboard** notification action, the Quick Settings tile (`ClipboardSendActivity` translucent `1x1` focusable overlay), `ACTION_PROCESS_TEXT`, and Android's native **Share → Nexus → Send to Clipboard** (`ACTION_SEND`).
  - See [Smart Clipboard architecture](docs/SMART_CLIPBOARD.md).
- **Phase 7 *(Next Milestone)*:** Notification mirroring and device/battery telemetry.

### Installing & Running `Nexus.Desktop` (Windows)

- **Windows Installer (`v0.6.3`):** Run `dist/installer/ProjectNexus-Setup-0.6.3-win-x64.exe` (self-contained `win-x64` build).
- **From Source:** If Nexus is already open, choose **Exit Nexus** from its system tray menu first, then run:

```powershell
dotnet run --project c:\Projects\Nexus\src\Nexus.Desktop\Nexus.Desktop.csproj
```

### Running the Android app

Open the `android` folder in Android Studio, select the **app** configuration and your phone or emulator, then click **Run**. To use the built debug APK directly, copy `android/app/build/outputs/apk/debug/app-debug.apk` to the phone and open it.

For a USB update from PowerShell, enable **Developer options → USB debugging** on the phone, connect it with a data cable, and accept the debugging prompt. From the repository root, run the following commands. The device should appear as `device` before installation. The `-r` flag keeps app data when updating a build signed with the same key.

```powershell
$adb = "$env:LOCALAPPDATA\Android\Sdk\platform-tools\adb.exe"
& $adb devices -l
& $adb -d install -r .\android\app\build\outputs\apk\debug\app-debug.apk
& $adb -d shell am start -n com.nexus.android/.MainActivity
```

For first-time pairing, connect both devices to the same trusted Wi-Fi network. On Windows, open **Overview**, start the host, and select **Pair a device**. On Android, tap **Pair a PC**, scan the QR code, and approve the request on Windows.

### Running `Nexus.Host` (CLI)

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
