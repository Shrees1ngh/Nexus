# Project Nexus

Nexus is a brand-independent, privacy-focused ecosystem designed to connect Windows and Android devices on a local network.

The desktop sidebar has Overview, My Devices, Notifications, Files, and Settings. On Android, Home shows your PC and its connection action. Open **Files → Transfers** for the queue and **Files → History** for past transfers. Android supports system, light, and dark appearance.

## Implementation history

- **Phase 1 & Phase 2 (Historical):** Preserved in [Development Log](docs/DEVELOPMENT_LOG.md) (initial HTTP + WebSocket prototype; superseded by native Windows and Android apps in Phase 4+).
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
- **Phase 7 *(In Progress — Feature 9 Implemented)*:** Android-to-Windows notification mirroring (`notifications.v1`, RAM-only Windows `Notifications` feed with **Mark as read** + unread-only watermarking, desktop alerts, privacy redaction, pause/resume, Android `NotificationListenerService` + per-app allowlist/blocklist filtering, atomic snapshot recovery, and two-phase single/batch dismissal); device/battery telemetry and later features remain upcoming.

### Installing & Running `Nexus.Desktop` (Windows)

- **Windows Installer (`v0.6.3`):** Run `dist/windows/Nexus-Windows-v0.6.3-x64-Setup.exe` (self-contained `win-x64` build).
- **From Visual Studio / IDE:** Open `windows/Nexus.slnx`.
- **From Source:** If Nexus is already open, choose **Exit Nexus** from its system tray menu first, then run:

```powershell
dotnet run --project .\windows\src\Nexus.Desktop\Nexus.Desktop.csproj
```

### Installing & Running the Android App

Open the `android/` directory in Android Studio, select the **app** configuration and your phone or emulator, then click **Run**.

To install the packaged debug APK directly (`dist/android/Nexus-Android-v0.6.3-debug.apk`), copy it to your phone or install via USB debugging (`-r` keeps app data when updating a build signed with the same key):

```powershell
$adb = "$env:LOCALAPPDATA\Android\Sdk\platform-tools\adb.exe"
& $adb devices -l
& $adb -d install -r .\dist\android\Nexus-Android-v0.6.3-debug.apk
& $adb -d shell am start -n com.nexus.android/.MainActivity
```

For first-time pairing, connect both devices to the same trusted Wi-Fi network. On Windows, open **Overview**, start the host, and select **Pair a device**. On Android, tap **Pair a PC**, scan the QR code, and approve the request on Windows.

### Running `Nexus.Host` (CLI)

- **Default (localhost-only, mDNS inactive):**
  ```powershell
  dotnet run --project .\windows\src\Nexus.Host\Nexus.Host.csproj
  ```
- **Explicit LAN mode (binds only to active non-virtual private LAN IPv4s and advertises `_nexus._tcp.local.`):**
  ```powershell
  dotnet run --project .\windows\src\Nexus.Host\Nexus.Host.csproj -- --lan
  ```

## Unified Build, Test & Package Commands

Run from the repository root:

```powershell
# Build
.\scripts\build.ps1 -Platform Android
.\scripts\build.ps1 -Platform Windows
.\scripts\build.ps1 -Platform All

# Run all Windows & Android regression suites
.\scripts\test.ps1

# Package Windows installer, Android debug APK, and SHA256SUMS.txt into dist/
.\scripts\package.ps1
```

### Build Output Locations

- `dist/android/Nexus-Android-v0.6.3-debug.apk` — Android debug APK
- `dist/windows/Nexus-Windows-v0.6.3-x64-Setup.exe` — Windows x64 Inno Setup installer
- `dist/SHA256SUMS.txt` — SHA-256 checksums for distributable artifacts

## Repository Structure

```text
Nexus/
├── android/            # Android Gradle project (Kotlin + Jetpack Compose)
├── windows/
│   ├── src/            # Nexus.Core, Nexus.Runtime, Nexus.Desktop, Nexus.Host
│   ├── tests/          # .NET regression suites & transfer benchmark
│   ├── installer/      # Inno Setup script, publish & firewall helpers
│   └── Nexus.slnx      # Windows Visual Studio / .NET solution
├── protocol/           # Shared protocol contracts & interoperability fixtures
├── docs/               # Architecture, protocol, roadmap, and dev logs
├── scripts/            # Unified build, test, and package PowerShell scripts
├── dist/               # Packaged build outputs (git-ignored)
├── README.md
├── AGENTS.md
└── .gitignore
```

## Prerequisites

- [.NET 11 SDK](https://dotnet.microsoft.com/) (`11.0.100` verified)
- Android Studio / Android SDK + JDK 17+ (for Android builds)
- [Inno Setup 6](https://jrsoftware.org/isinfo.php) (for Windows installer packaging)
- Windows PC and Android phone on the **same trusted Wi-Fi network**

## Documentation

- [Architecture](docs/ARCHITECTURE.md)
- [Protocol](docs/PROTOCOL.md)
- [Smart Clipboard](docs/SMART_CLIPBOARD.md)
- [Roadmap](docs/ROADMAP.md)
- [Development Log](docs/DEVELOPMENT_LOG.md)
