# Wireless webcam — Architecture, Usage & Known Limitations

## Status

**Wireless webcam** is implemented and physically verified end-to-end between Android (`Motorola Edge 50 Fusion`) and Windows 11 (`x64`, build `26300`), including **Windows Camera** and **Google Meet** via **Nexus Virtual Camera**.

## Architecture

```text
Android Camera2 (4:3 sensor-native, EIS off, continuous AF)
        │
        ▼
MediaCodec H.264 Hardware Encoder (Annex B normalized)
        │
        ▼
Authenticated Pinned WSS (/ws/webcam, header-only token auth)
        │
        ▼
Windows Media Foundation H.264 Decoder (Nexus.H264Decoder.dll)
        │
        ▼
NV12 Transform (CW 0/90/180/270 rotation + bilinear 1280×720 Fill)
        │
        ▼
Seqlock Cross-Process Frame Sharing (WebcamFramePublisher ↔ SharedMemoryFrameReader)
        │
        ▼
Nexus Virtual Camera (Nexus.VirtualCamera.dll, IMFMediaSourceEx, ~30 FPS)
        │
        ▼
Windows Camera Frame Server (svchost.exe)
        │
        ▼
Windows Camera / Google Meet / Zoom / Teams / Discord / OBS Studio
```

## Capabilities

- **Quality presets:** `480p` (Data Saver, 2 Mbps), `720p` (Balanced, 5 Mbps, default), and `1080p` (High Quality, 8 Mbps) where supported by the phone sensor and encoder.
- **Framing & orientation:** Automatic orientation correction with consistent `1280×720` (`16:9`) Fill landscape output across both portrait and landscape phone orientations.
- **Synced mirroring:** Front camera is mirrored identically on both Android and Windows previews; rear camera stays unmirrored. Transmitted virtual camera output remains unmirrored by default to avoid double-mirroring in apps such as Google Meet.
- **Remote controls:** Start request, Front/Rear camera switch, quality preset, zoom slider, flashlight (where supported), Pause/Resume (freeze-frame while stopping physical camera capture), and Stop.
- **Android experience:** Single-surface automatic `16:9` camera-only Picture-in-Picture on Home / Back while active (with `sourceRectHint`), tap-to-focus preview, and a clean icon-driven UI.
- **Windows experience:** Live `WriteableBitmap` preview inside the rounded `16:9` workspace (using `Nexus.H264Decoder.dll` when installed or the built-in pure-C# Windows Media Foundation `CLSID_CMSH264DecoderMFT` COM fallback automatically), fullscreen preview window, live tile on **Home** and **Tools**, non-blocking Virtual Camera setup bar (so in-app streaming works immediately even before external Virtual Camera registration), and clean UAC-elevated **Set up virtual camera** / **Repair** setup when native components are present.

## Session Lifecycle & Privacy Controls

- **Explicit authorization:** Video connections require an authorized webcam session bound to a trusted device with short-lived header-only credentials (`X-Nexus-Webcam-Session` / `X-Nexus-Webcam-Token`). Credentials are never placed in URL query strings.
- **Lock-screen request sheet:** When a trusted PC requests the webcam while the phone is locked, a high-priority notification and full-width `WebcamRequestActivity` bottom sheet appear with **Accept** and **Decline**. Tapping **Accept** invokes `KeyguardManager.requestDismissKeyguard()` so the webcam starts only after the device is unlocked.
- **Single-tap Accept:** Tapping **Accept** directly on the heads-up notification avoids showing a duplicate confirmation dialog inside the app.
- **Locked-screen streaming preference:** **Keep streaming when locked** defaults to **OFF**. When off, locking the phone stops camera capture immediately and never auto-restarts on unlock.
- **Recents removal & PiP dismissal:** Swiping Nexus away from Android Recents or dismissing the PiP window terminates capture immediately.
- **Explicit Stop:** Immediately stops encoding, revokes the session, clears volatile paused/preview frame caches, wipes the published IPC buffer, and restores the Windows standby frame.
- **Bounded recovery:** Transient video transport drops enter a bounded `15 s` recovery window with exponential backoff and jitter. Explicit Stop or revocation always cancels recovery.

## Identifiers

- **Windows virtual camera friendly name:** `Nexus Virtual Camera`
- **Media Source CLSID:** `{11873CA2-6D74-49EB-9AFB-51400DB2E86F}`
- **Diagnostic mode attribute GUID:** `{5816054E-7C94-4EA2-9495-A640CA3B1AC5}`
- **Frame source type attribute GUID:** `{CB3C4D37-8187-41BF-9731-3BF9C5B65FD6}`
- **ABI version:** `1`

## Supported Output Formats

| Resolution | Frame Rate | Pixel Format | Frame Size | Measured Live Frame Server Output |
|---|---|---|---|---|
| 640 × 480 | 30 FPS | NV12 | 460,800 bytes | 150 frames in 5016 ms (~29.90 FPS) |
| 1280 × 720 | 30 FPS | NV12 | 1,382,400 bytes | 150 frames in 5016 ms (~29.90 FPS) |
| 1920 × 1080 | 30 FPS | NV12 | 3,110,400 bytes | 150 frames in 5017 ms (~29.90 FPS) |

## Developer Prerequisites & Native Commands

End users do not need MSVC, CMake, or the Windows SDK when using prebuilt native binaries. Developers building the native virtual camera and decoder from source need Visual Studio 2022 Build Tools (MSVC C++ x64), Windows 11 SDK (`10.0.22000.0+`), and CMake `3.22+`.

```powershell
# Build native binaries (Nexus.VirtualCamera.dll + Nexus.H264Decoder.dll) and run tests
.\scripts\build-virtual-camera.ps1 -Configuration Release -RunTests

# Direct COM activation & 20-cycle lifecycle probe (no elevation required)
.\windows\src\Nexus.VirtualCamera\build\Release\Nexus.VirtualCamera.ActivationProbe.exe .\windows\src\Nexus.VirtualCamera\build\Release\Nexus.VirtualCamera.dll

# Register / repair / status / unregister (Administrator PowerShell)
.\scripts\register-virtual-camera.ps1 -Action Register
.\scripts\register-virtual-camera.ps1 -Action Repair
.\scripts\register-virtual-camera.ps1 -Action Status
.\scripts\register-virtual-camera.ps1 -Action Unregister

# Live Frame Server async capture smoke test
.\scripts\register-virtual-camera.ps1 -Action SmokeTest
```

## Known Limitations & Production-Release Blockers

1. **Temporary file-backed IPC (`%ProgramData%\ProjectNexus\vcam-frame.bin`):** Although restricted DACLs, reparse-point rejection, zero-on-clear, and seqlock ordering are implemented, file-backed memory mapping cannot guarantee secure physical erasure of SSD blocks and does not provide full multi-user session isolation. A non-file-backed IPC broker is required before broad production release.
2. **Android horizontal quick-switch gesture:** On some Android gesture launchers (including Motorola), swiping horizontally along the bottom gesture bar switches directly between recent tasks without firing `onUserLeaveHint()` or `setAutoEnterEnabled(true)`. Swipe-up Home and Back gestures reliably trigger automatic `16:9` PiP.
3. **Android 14+ full-screen lock-screen intent:** When the screen is already on at the lock screen, Android displays a heads-up Accept/Reject banner instead of launching a full-screen activity. Full-screen bottom-sheet presentation requires the screen to be off and the app's full-screen notification permission enabled.
4. **Windows installer bundling of native registration:** Automated elevated registration of `Nexus.VirtualCamera.dll` and `Nexus.H264Decoder.dll` inside `Nexus.Desktop.iss` remains to be finalized for standalone end-user installation.
