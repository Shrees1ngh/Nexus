#pragma once

#include <cstdint>

#ifdef _WIN32
#include <guiddef.h>
#endif

namespace nexus::vcam {

// User-facing camera name enumerated by Windows Camera Frame Server and apps.
inline constexpr wchar_t kCameraFriendlyName[] = L"Nexus Virtual Camera";
inline constexpr wchar_t kCameraDescription[] = L"Nexus Phone as Wireless Webcam virtual camera";
inline constexpr wchar_t kCameraVendor[] = L"Project Nexus";
inline constexpr wchar_t kCameraSymbolicName[] = L"NexusVirtualCamera";

// Freshly generated unique identifiers for Project Nexus (never copied from SDK samples).
// CLSID_NexusVirtualCameraSource: {11873CA2-6D74-49EB-9AFB-51400DB2E86F}
inline constexpr wchar_t kMediaSourceClsidString[] = L"{11873CA2-6D74-49EB-9AFB-51400DB2E86F}";
inline constexpr char kMediaSourceClsidAscii[] = "{11873CA2-6D74-49EB-9AFB-51400DB2E86F}";

// GUID_NexusDiagnosticModeAttr: {5816054E-7C94-4EA2-9495-A640CA3B1AC5}
inline constexpr wchar_t kDiagnosticModeAttrGuidString[] = L"{5816054E-7C94-4EA2-9495-A640CA3B1AC5}";

// GUID_NexusFrameSourceTypeAttr: {CB3C4D37-8187-41BF-9731-3BF9C5B65FD6}
inline constexpr wchar_t kFrameSourceTypeAttrGuidString[] = L"{CB3C4D37-8187-41BF-9731-3BF9C5B65FD6}";

// Cross-process diagnostic control registry key (readable by Frame Server LOCAL SERVICE).
inline constexpr wchar_t kDiagnosticRegKeyPath[] = L"SOFTWARE\\ProjectNexus\\VirtualCamera";
inline constexpr wchar_t kDiagnosticModeValueName[] = L"DiagnosticMode";
inline constexpr wchar_t kDiagnosticExpiresValueName[] = L"DiagnosticExpiresUtcUnix";

// Default TTL (seconds) for diagnostic feed so stale state reverts automatically to standby.
inline constexpr uint64_t kDiagnosticDefaultTtlSeconds = 3600;

// Current ABI version exported by Nexus.VirtualCamera.dll.
inline constexpr uint32_t kAbiVersion = 1;

// Minimum Windows build required for MFCreateVirtualCamera (Windows 11 21H2).
inline constexpr uint32_t kMinWindowsBuild = 22000;

#ifdef _WIN32
// {11873CA2-6D74-49EB-9AFB-51400DB2E86F}
inline constexpr GUID CLSID_NexusVirtualCameraSource = {
    0x11873ca2, 0x6d74, 0x49eb, {0x9a, 0xfb, 0x51, 0x40, 0x0d, 0xb2, 0xe8, 0x6f}
};

// {5816054E-7C94-4EA2-9495-A640CA3B1AC5}
inline constexpr GUID GUID_NexusDiagnosticModeAttr = {
    0x5816054e, 0x7c94, 0x4ea2, {0x94, 0x95, 0xa6, 0x40, 0xca, 0x3b, 0x1a, 0xc5}
};

// {CB3C4D37-8187-41BF-9731-3BF9C5B65FD6}
inline constexpr GUID GUID_NexusFrameSourceTypeAttr = {
    0xcb3c4d37, 0x8187, 0x41bf, {0x97, 0x31, 0x3b, 0xf9, 0xc5, 0xb6, 0x5f, 0xd6}
};
#endif

} // namespace nexus::vcam
