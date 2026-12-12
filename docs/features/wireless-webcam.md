# Phone as Wireless Webcam — Windows Virtual Camera Foundation

## Status

The **Windows Virtual Camera Foundation** is functional and verified locally on Windows 11 (x64, build `26300`).

Android Camera2 capture, MediaCodec H.264 encoding, wireless video transport, Windows H.264 decoding, and full production installer bundling are **not implemented yet**.

### Verified Working
- Native C++20 Media Foundation virtual camera COM component (`windows/src/Nexus.VirtualCamera/`).
- `IMFActivate` + `IMFAttributes` activation object (`NexusMediaSourceActivate`) with proper `DetachObject()` destruction semantics (releasing `IMFActivate` never shuts down an active media source).
- Mandatory `IMFMediaSourceEx`, `IMFGetService`, `IKsControl`, and `IMFMediaStream2` interfaces.
- `HKLM` COM registration and `MFCreateVirtualCamera` (`MFVirtualCameraLifetime_System`, `MFVirtualCameraAccess_AllUsers`) registration/removal/status CLI (`Nexus.VirtualCamera.Control.exe`).
- Windows Camera Frame Server integration with `MF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES = MFFrameSourceTypes_Color`, QPC-correlated `MFGetSystemTime()` timestamps, and `MFCreate2DMediaBuffer` (`IMF2DBuffer::Lock2D`) NV12 allocation.
- Non-blocking `MFScheduleWorkItemEx` frame pacing with bounded pending-request queue (`8` max) and burst-free deadline recovery (~`29.90 FPS` across all three resolutions).
- Neutral standby frame (`NEXUS CAMERA — WAITING FOR PHONE CONNECTION`) and animated diagnostic test feed (color bars, moving indicator, resolution, timestamp, incrementing frame counter) toggled via cross-process `HKLM\SOFTWARE\ProjectNexus\VirtualCamera` state with a 1-hour TTL.
- Physical verification completed in **Windows Camera** (standby and diagnostic modes) and **Google Meet** self-view.
- Automated native unit tests (`34/34`), COM activation & 20-cycle lifecycle probe (`0` failures), live Frame Server smoke tests (`150` frames × 3 resolutions), and existing Windows regression test suites.

## Architecture

```text
StandbyFrameProvider / SyntheticFrameProvider / LatestFrameSlot (future H.264 decoder)
        │
        ▼
FrameSourceRouter  (monotonic timestamps, stale-frame fallback)
        │
        ▼
NexusMediaStream (IMFMediaStream2 + IKsControl + MFScheduleWorkItemEx 30 FPS pacer)
        │
        ▼
NexusMediaSource (IMFMediaSourceEx + IMFGetService + IKsControl)
        │
        ▼
NexusMediaSourceActivate (IMFActivate + IMFAttributes)
        │
        ▼
Windows Camera Frame Server (svchost.exe)
        │
        ▼
Windows Camera / Google Meet / Zoom / Teams / Discord / OBS Studio
```

## Identifiers

Generated uniquely for Project Nexus (not copied from Microsoft samples):
- **Friendly name:** `Nexus Virtual Camera`
- **Media Source CLSID:** `{11873CA2-6D74-49EB-9AFB-51400DB2E86F}`
- **Diagnostic mode attribute GUID:** `{5816054E-7C94-4EA2-9495-A640CA3B1AC5}`
- **Frame source type attribute GUID:** `{CB3C4D37-8187-41BF-9731-3BF9C5B65FD6}`
- **ABI version:** `1`

## Supported Video Formats

| Resolution | Frame Rate | Pixel Format | Frame Size | Measured Live Frame Server Output |
|---|---|---|---|---|
| 640 × 480 | 30 FPS | NV12 | 460,800 bytes | 150 frames in 5016 ms (~29.90 FPS) |
| 1280 × 720 | 30 FPS | NV12 | 1,382,400 bytes | 150 frames in 5016 ms (~29.90 FPS) |
| 1920 × 1080 | 30 FPS | NV12 | 3,110,400 bytes | 150 frames in 5017 ms (~29.90 FPS) |

4K, 60 FPS, HDR, and odd dimensions are rejected.

## Prerequisites

- **Runtime:** Windows 11 (build `22000` or later), x64. Older Windows builds gracefully report the feature as unavailable without affecting other Nexus features.
- **Native build tools:** Visual Studio 2022 Build Tools (MSVC C++ x64), Windows 11 SDK (`10.0.22000.0+`, verified on `10.0.26100.0`), and CMake `3.22+`.

## Build, Registration & Verification Commands

```powershell
# Build native binaries and run native core tests
.\scripts\build-virtual-camera.ps1 -Configuration Release -RunTests

# Direct COM activation & 20-cycle lifecycle probe (no elevation needed)
.\windows\src\Nexus.VirtualCamera\build\Release\Nexus.VirtualCamera.ActivationProbe.exe .\windows\src\Nexus.VirtualCamera\build\Release\Nexus.VirtualCamera.dll

# Register / repair / status / unregister (Administrator PowerShell for HKLM + MFCreateVirtualCamera)
.\scripts\register-virtual-camera.ps1 -Action Register
.\scripts\register-virtual-camera.ps1 -Action Repair
.\scripts\register-virtual-camera.ps1 -Action Status
.\scripts\register-virtual-camera.ps1 -Action Unregister

# Toggle cross-process diagnostic feed (Administrator PowerShell)
.\scripts\register-virtual-camera.ps1 -Action DiagOn
.\scripts\register-virtual-camera.ps1 -Action DiagOff

# Live Frame Server async capture smoke test (no elevation needed once registered)
.\scripts\register-virtual-camera.ps1 -Action SmokeTest
```

## Security & Privacy

- Does not activate the Android camera or physical Windows webcam.
- Does not record or persist video frames to disk.
- Diagnostic mode defaults to off (neutral standby frame) and expires automatically after 1 hour (`DiagnosticExpiresUtcUnix`).
- `DllRegisterServer()` strictly requires `HKLM` (no silent `HKCU` fallback) so Frame Server (`LOCAL SERVICE`) activation matches registration scope.
- `SharedMemoryFrameProtocol.h` defines the bounded, seqlock-protected contract for future decoded Android frames; restrictive SDDL ACL enforcement will be implemented alongside the shared-memory producer/consumer.

## Known Limitations & Pending Work

- **Android & streaming pipeline:** Android Camera2 capture, MediaCodec H.264 encoding, isolated LAN video transport, and Windows H.264 decoding are not yet implemented.
- **Production installer:** `Nexus.Desktop.iss` runs `Nexus.VirtualCamera.Control.exe remove` and `regsvr32 /u /s` on uninstall when present, but production bundling into a secured `Program Files\Nexus\VirtualCamera` path with elevated setup/upgrade handling is still pending.
- **Subtle restart race:** `NexusMediaStream`'s `MFScheduleWorkItemEx` callback does not yet carry a generation counter to discard a callback that was already executing concurrently during a rapid `Stop()` → `Start()` transition.
- **Extended soak & multi-app verification:** 10-minute continuous soak profiling, multi-consumer concurrency checks, and manual verification in Zoom, Microsoft Teams, Discord, and OBS Studio remain pending.
