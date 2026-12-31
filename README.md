<p align="center">
  <img src="windows/src/Nexus.Desktop/Assets/nexus_logo.png" alt="Nexus Logo" width="88" />
</p>

# Nexus

Nexus is a brand-independent, privacy-focused ecosystem connecting **Windows** and **Android** devices over your local Wi-Fi network.

## Supported Platforms

- **Windows:** `.NET 11` WPF desktop application (`windows/src/Nexus.Desktop/`) + shared runtime (`windows/src/Nexus.Runtime/`) and CLI host (`windows/src/Nexus.Host/`).
- **Android:** Kotlin + Jetpack Compose application (`android/`) using Material 3 and standard public Android APIs.

## Current Features

- **Windows Desktop UI:** Graphite & Citron design system with System, Light, Dark, and High Contrast modes, bundled Figtree typography, reactive vector doodle background, 8-destination vertical navigation rail, 7-category Settings with live search, and a dedicated Troubleshooting dialog.
- **Secure Pairing & Trust:** QR pairing (`QRCoder` + CameraX/ML Kit) with ECDSA P-256 device identities, exact-leaf TLS 1.2/1.3 certificate pinning, DPAPI/SQLite storage on Windows, and Android Keystore AES-256-GCM storage on Android.
- **Automatic Discovery & Connectivity:** mDNS (`_nexus._tcp.local.`), hotspot-aware UDP announcements, foreground/background auto-reconnect with exponential backoff, Windows system tray lifecycle, and optional startup integration.
- **Bidirectional File Transfers:** Authenticated HTTPS streaming with incremental SHA-256 verification, sequential queue management, multi-file and folder transfers, pause/resume checkpoint recovery, Windows Explorer **Send with Nexus**, and Android native share-sheet integration.
- **Phone Storage Browser (`phone.storage.v1`):** Browse Android shared storage from Windows after enabling Android's all-files access setting, then download files or folders over the authenticated local connection and streaming transfer pipeline. Other apps' private data and Android-protected system folders remain inaccessible.
- **PC Storage Browser (`pc.storage.v1`)** starts disabled for each phone. In Windows Settings → Devices → PC Storage Access, choose a phone, enable access and add individual read-only folders. Removable folders also require the removable storage switch. Revoke all access clears the selection.
- **Phone Gallery** loads thumbnails and photo previews into memory. Zoom requests more detail. Use Download to save an original or Share to export it. Videos play from the phone in the viewer using Windows codecs. Click the video or press Space to pause or resume. Use updated apps on both devices for these privacy controls.
- **Smart Clipboard (Standard Mode):** Opt-in bidirectional text and rich HTML sync (`clipboard.sync.v1`), automatic Windows-to-Android screenshot/image sync (`clipboard.media.v1`), `CF_HDROP` file staging, optional `Win+V` inclusion, and opt-in encrypted local clipboard history. See [Smart Clipboard Architecture](docs/SMART_CLIPBOARD.md).
- **Notification Mirroring & Unified Messages Hub:** Real-time Android-to-Windows notification and message stream (`notifications.v1`) held strictly in RAM, presented on Windows in a single **Messages** tab with a dynamic `SMS` / `WhatsApp` / `Telegram` / app channel tree (`MessageChannelClassifier`), **Mark as read**, two-phase dismissal, privacy redaction, pause/resume, and per-app allowlist/blocklist filtering.
- **Device Information & Battery Status:** Event-driven Android battery, charging state, optional health/temperature, power-save mode, coarse network transport, and OS/hardware identity sync (`device.info.v1`) over encrypted WSS, displayed live in Windows Home and Workspace Device Health with per-host opt-out privacy controls.
- **Media Controls (`media.controls.v1`):** Per-host opt-in Windows-to-Android playback controls (Play/Pause, Toggle Play/Pause, Previous/Next, Stop, Seek Forward/Backward via `ACTION_SEEK_TO`), multi-session switcher, manual **Refresh**, presentation-only progress interpolation, and SHA-256/header-verified album artwork kept strictly in RAM with independent pause and hide-metadata privacy controls.
- **Phone Controls (`device.controls.v1`):** Per-host opt-in Windows-to-Android control over Android media volume slider, screen brightness slider (`Settings.System.canWrite`), Do Not Disturb toggle (`isNotificationPolicyAccessGranted`), rear camera flashlight/torch (`CameraManager` with camera-in-use `Busy` detection), ring mode cycling (`Normal`/`Vibrate`/`Silent` with DND policy checks), and live audio output routing readout (with active-call speakerphone toggle where Android OS permits).
- **Wireless webcam:** Use an Android phone as a wireless Windows webcam via the system-wide **Nexus Virtual Camera** (Windows 11 x64). Includes Camera2 capture, hardware H.264 encoding, pinned `wss://` video transport, Media Foundation H.264 decoding, live desktop preview, `480p`/`720p`/`1080p` quality presets, front/rear switching, remote zoom & flashlight, freeze-frame Pause/Resume, automatic camera-only Picture-in-Picture, explicit lock-screen approval (`Accept` requires device unlock), and user-controlled locked-screen streaming (off by default). See [Wireless webcam](docs/features/wireless-webcam.md).
- **Quick Actions & Ecosystem Tools (`device.find.v1`, `pc.remote.v1`, `screen.mirror.v1`, `pc.display.v1`):** All 8 Home Quick Action tiles and interactive Tools workspaces are live:
  - **Find phone (`device.find.v1`):** Rings your phone at `USAGE_ALARM` audio + vibration + optional SOS torch flash even when media/ringer is muted, with notification **Stop ringing** action, 5–120s auto-stop, and per-host opt-out.
  - **Control phone (`device.controls.v1`):** One-tap Home focus/highlight + live Phone controls sync for media volume, brightness, audio route, DND, torch, and ring mode.
  - **Mirror screen (`screen.mirror.v1`):** Real-time Android → Windows video with optional mouse and keyboard control in both viewers.
  - **PC remote (`pc.remote.v1`):** Opt-in (`default = false`) Android → Windows trackpad, Unicode keyboard, presentation remote (`F5`/`Shift+F5`/arrows/`B`/`Esc`), CoreAudio master volume/mute, media keys, and confirmed `LockWorkStation`.
  - **Second screen (`pc.display.v1`):** User-mode Windows monitor casting over `/ws/display` (`NXDP` JPEG frames + monitor selector + optional touch-to-click input gated by PC Remote permission; notes transparently when no `IddCx` extended display driver is installed).

### Control a mirrored Android screen

On Android, open **Tools → Cross Control**, enable the Nexus accessibility service and turn on **Allow mouse sharing** for your paired PC. Start a new mirror session, choose **Allow control** and approve entire-screen sharing. Choose **View only** to share without granting mirror input.

On Windows, select **Control phone** above the preview. Click to tap, hold and release for a long press, drag and release to swipe, use the wheel to scroll, or right-click for Back. Click an editable field before typing. Password fields and some custom editors do not support this input path. **Stop control** leaves video running. The phone's **STOP** overlay revokes control for that mirror session.

### Phone calls on Windows

In the active popup, select **Audio** to switch between **Phone** and **PC** or choose a PC speaker and microphone independently. Press Escape to close the controls. **Windows call default** follows your Windows communications devices. If a saved device disconnects, Nexus uses an available fallback and restores the saved choice when it returns. Hover over each selector to check the active device.

For multipoint earbuds, answer on the earbuds to keep audio on the phone side. **Phone or headset** means Android controls the route. Answer on the laptop to request PC audio once. Android chooses which paired headset receives audio when you switch back to **Phone**.

If you can hear the caller but they cannot hear you, check the call mute control and your selected microphone. The Windows call log reports whether a mic signal reaches the Bluetooth playback buffer. This cannot confirm what the caller hears.

If Bluetooth restarts during desktop call setup, Nexus attempts to reconnect the registered phone once. A successful Bluetooth connection alone does not confirm two-way sound.

Calls answered on the phone stay there until you select **Audio → PC** in the popup or **Use PC audio** in the Calls tab. You can switch again during the same call. Desktop Answer and Dial request PC audio automatically. Leave the phone's call mute off when testing the laptop microphone.

Enable Calls on both devices, pair the phone over Bluetooth and use the signed Windows MSIX for hands-free audio. Dial sends a command to Android. Answer first tries the matching Windows Bluetooth line, with Android as a fallback. Select the laptop speakers and microphone under Calls → PC call audio. Windows can report a PC route even if audio is silent, so verify both directions with a live call.

## Planned Features

- Two-way carrier SMS composer integration (Feature 13)
- Gallery sync and automatic Folder sync
- Extended hardware virtual monitor driver (`IddCx`) and cross-device Workspace continuity

## Security & Privacy Architecture

- **Local-First Transport:** HTTPS and `wss://` only — plaintext HTTP/WS connections are rejected.
- **Identity & Pinning:** Persistent ECDSA P-256 keys per device paired with exact-leaf SHA-256 TLS certificate pinning and session-bound challenge-response authentication.
- **Minimal Exposure:** Notification feeds remain in RAM only, exported diagnostic reports strip private keys and sensitive clipboard/notification contents, and Android clipboard access uses standard public APIs without root, Shizuku, or Accessibility workarounds.
- See [Protocol Specification](docs/PROTOCOL.md), [Threat Model](docs/THREAT_MODEL.md), and [Security Review](docs/SECURITY-REVIEW.md).

## Wireless webcam Usage

1. Connect your Android phone and Windows PC on the same trusted Wi-Fi network through Nexus.
2. Open **Wireless webcam** from **Home** or **Tools** on Windows (or **Tools → Wireless webcam** on Android).
3. Start the webcam from either device; if the phone is locked, approve the request and unlock the phone.
4. Select **Nexus Virtual Camera** inside Windows Camera, Google Meet, Zoom, Teams, Discord, or OBS Studio.
5. Tap **Stop** when finished to release the camera immediately and restore the standby screen.

## Installation

### Windows (`Nexus.Desktop`)

- **Installer (`v0.7.0`):** Run `dist/windows/Nexus-Windows-v0.7.0-x64-Setup.exe` (self-contained `win-x64` build).
- **From Source:** If Nexus is already running, choose **Exit Nexus** from the system tray or **Settings → General**, then run:

```powershell
dotnet run --project .\windows\src\Nexus.Desktop\Nexus.Desktop.csproj
```

### Android

Open `android/` in Android Studio, select the **app** configuration and your phone or emulator, and click **Run**, or install the packaged debug APK via `adb`:

```powershell
$adb = "$env:LOCALAPPDATA\Android\Sdk\platform-tools\adb.exe"
& $adb devices -l
& $adb -d install -r .\dist\android\Nexus-Android-v0.7.0-debug.apk
& $adb -d shell am start -n com.nexus.android/.MainActivity
```

For first-time pairing, connect both devices to the same trusted Wi-Fi network, click **Pair phone** (or **Settings → Devices → Pair new device**) on Windows, scan the QR code on Android, and approve the pairing request on Windows.

### CLI Host (`Nexus.Host`)

- **Default (localhost-only, mDNS inactive):**
  ```powershell
  dotnet run --project .\windows\src\Nexus.Host\Nexus.Host.csproj
  ```
- **LAN mode (binds to active non-virtual private LAN IPv4s and advertises `_nexus._tcp.local.`):**
  ```powershell
  dotnet run --project .\windows\src\Nexus.Host\Nexus.Host.csproj -- --lan
  ```

## Build, Test & Package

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

## Prerequisites

- [.NET 11 SDK](https://dotnet.microsoft.com/) (`11.0.100` verified)
- Android Studio / Android SDK + JDK 17+ (for Android builds)
- [Inno Setup 6](https://jrsoftware.org/isinfo.php) (for Windows installer packaging)
- Windows PC and Android phone on the **same trusted Wi-Fi network**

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
├── docs/               # Architecture, protocol, security, and roadmap docs
├── scripts/            # Unified build, test, and package PowerShell scripts
├── dist/               # Packaged build outputs (git-ignored)
├── README.md
├── AGENTS.md
└── .gitignore
```

## Documentation & Contributing

- [Architecture](docs/ARCHITECTURE.md)
- [Protocol Specification](docs/PROTOCOL.md)
- [Wireless webcam](docs/features/wireless-webcam.md)
- [Smart Clipboard](docs/SMART_CLIPBOARD.md)
- [Roadmap](docs/ROADMAP.md)
- [Development Log](docs/DEVELOPMENT_LOG.md)
- [Engineering Guidelines](AGENTS.md)

Contributions are welcome via pull requests against `main` after running `.\scripts\test.ps1` and keeping documentation synchronized with implementation changes.

## Licences & Third-Party Notices

- **Figtree Font:** Bundled under the **SIL Open Font License 1.1** ([OFL.txt](windows/src/Nexus.Desktop/Assets/Fonts/OFL.txt)).
- **Libraries:** Built with `.NET`, `QRCoder`, `Makaretu.Dns`, `Microsoft.Data.Sqlite`, and AndroidX / Jetpack Compose.
