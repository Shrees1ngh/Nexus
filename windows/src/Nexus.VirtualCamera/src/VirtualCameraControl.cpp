#ifdef _WIN32

#include <cstdint>
#include <cstring>
#include <ctime>
#include <iostream>
#include <string>
#include <vector>

#include <windows.h>
#include <mfapi.h>
#include <mferror.h>
#include <mfidl.h>
#include <mfobjects.h>
#include <mfvirtualcamera.h>
#include <wrl/client.h>

#include "nexus_vcam/NexusGuids.h"

using Microsoft::WRL::ComPtr;

namespace {

bool WriteDiagnosticFlag(bool enabled) {
    HKEY key = nullptr;
    LONG status = RegCreateKeyExW(
        HKEY_LOCAL_MACHINE,
        nexus::vcam::kDiagnosticRegKeyPath,
        0,
        nullptr,
        REG_OPTION_NON_VOLATILE,
        KEY_WRITE,
        nullptr,
        &key,
        nullptr);
    if (status != ERROR_SUCCESS || !key) {
        std::cerr << "ERROR: Failed to open HKLM\\" << "SOFTWARE\\ProjectNexus\\VirtualCamera"
                  << " (Win32 error " << status << "). Run as Administrator.\n";
        return false;
    }

    const DWORD val = enabled ? 1u : 0u;
    status = RegSetValueExW(
        key,
        nexus::vcam::kDiagnosticModeValueName,
        0,
        REG_DWORD,
        reinterpret_cast<const BYTE*>(&val),
        sizeof(val));
    if (status == ERROR_SUCCESS) {
        const uint64_t expiresUnix = enabled
            ? (static_cast<uint64_t>(std::time(nullptr)) + nexus::vcam::kDiagnosticDefaultTtlSeconds)
            : 0ULL;
        status = RegSetValueExW(
            key,
            nexus::vcam::kDiagnosticExpiresValueName,
            0,
            REG_QWORD,
            reinterpret_cast<const BYTE*>(&expiresUnix),
            sizeof(expiresUnix));
    }
    RegCloseKey(key);
    if (status != ERROR_SUCCESS) {
        std::cerr << "ERROR: Failed to write diagnostic flag (Win32 error " << status << ").\n";
        return false;
    }
    return true;
}

bool EnumerateNexusCameras(std::vector<std::pair<std::wstring, std::wstring>>& outMatches) {
    outMatches.clear();
    ComPtr<IMFAttributes> attrs;
    HRESULT hr = MFCreateAttributes(&attrs, 1);
    if (FAILED(hr)) return false;
    hr = attrs->SetGUID(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID);
    if (FAILED(hr)) return false;

    IMFActivate** devices = nullptr;
    UINT32 count = 0;
    hr = MFEnumDeviceSources(attrs.Get(), &devices, &count);
    if (FAILED(hr)) return false;

    const std::wstring prefix(nexus::vcam::kCameraFriendlyName);
    for (UINT32 i = 0; i < count; ++i) {
        if (!devices[i]) continue;
        WCHAR* friendly = nullptr;
        UINT32 friendlyLen = 0;
        WCHAR* symLink = nullptr;
        UINT32 symLen = 0;

        if (SUCCEEDED(devices[i]->GetAllocatedString(MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME, &friendly, &friendlyLen)) && friendly) {
            std::wstring name(friendly);
            // Match prefix to handle any Windows-applied virtual camera suffix.
            if (name.rfind(prefix, 0) == 0) {
                std::wstring link;
                if (SUCCEEDED(devices[i]->GetAllocatedString(
                        MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK, &symLink, &symLen)) && symLink) {
                    link = symLink;
                    CoTaskMemFree(symLink);
                }
                outMatches.emplace_back(std::move(name), std::move(link));
            }
            CoTaskMemFree(friendly);
        }
        devices[i]->Release();
    }
    CoTaskMemFree(devices);
    return true;
}

int RegisterCamera() {
    ComPtr<IMFVirtualCamera> vcam;
    HRESULT hr = MFCreateVirtualCamera(
        MFVirtualCameraType_SoftwareCameraSource,
        MFVirtualCameraLifetime_System,
        MFVirtualCameraAccess_AllUsers,
        nexus::vcam::kCameraFriendlyName,
        nexus::vcam::kMediaSourceClsidString,
        nullptr,
        0,
        &vcam);
    if (FAILED(hr)) {
        std::cerr << "ERROR: MFCreateVirtualCamera failed (hr=0x" << std::hex << hr << std::dec << ").\n";
        std::cerr << "Ensure COM server is registered in HKLM and run as Administrator.\n";
        return 1;
    }

    hr = vcam->Start(nullptr);
    if (FAILED(hr)) {
        std::cerr << "ERROR: IMFVirtualCamera::Start failed (hr=0x" << std::hex << hr << std::dec << ").\n";
        return 2;
    }

    std::cout << "Registered and started Nexus Virtual Camera (System lifetime, AllUsers access).\n";
    return 0;
}

int RemoveCamera() {
    ComPtr<IMFVirtualCamera> vcam;
    HRESULT hr = MFCreateVirtualCamera(
        MFVirtualCameraType_SoftwareCameraSource,
        MFVirtualCameraLifetime_System,
        MFVirtualCameraAccess_AllUsers,
        nexus::vcam::kCameraFriendlyName,
        nexus::vcam::kMediaSourceClsidString,
        nullptr,
        0,
        &vcam);
    if (FAILED(hr)) {
        std::cerr << "ERROR: MFCreateVirtualCamera failed during removal (hr=0x" << std::hex << hr << std::dec << ").\n";
        return 1;
    }

    hr = vcam->Remove();
    const HRESULT hrShutdown = vcam->Shutdown();
    if (FAILED(hr)) {
        if (hr == MF_E_INVALIDREQUEST) {
            std::vector<std::pair<std::wstring, std::wstring>> remaining;
            if (EnumerateNexusCameras(remaining) && remaining.empty()) {
                WriteDiagnosticFlag(false);
                std::cout << "Nexus Virtual Camera was not registered (nothing to remove).\n";
                return 0;
            }
        }
        std::cerr << "ERROR: IMFVirtualCamera::Remove failed (hr=0x" << std::hex << hr << std::dec << ").\n";
        return 2;
    }
    if (FAILED(hrShutdown)) {
        std::cerr << "WARNING: IMFVirtualCamera::Shutdown returned hr=0x" << std::hex << hrShutdown << std::dec << ".\n";
    }

    WriteDiagnosticFlag(false);
    std::cout << "Removed Nexus Virtual Camera registration.\n";
    return 0;
}

int PrintStatus() {
    std::vector<std::pair<std::wstring, std::wstring>> matches;
    if (!EnumerateNexusCameras(matches)) {
        std::cerr << "ERROR: MFEnumDeviceSources failed.\n";
        return 1;
    }

    std::cout << "Enumerated Nexus virtual cameras: " << matches.size() << "\n";
    for (const auto& [name, link] : matches) {
        std::wcout << L"  - Name: " << name << L"\n";
        std::wcout << L"    Link: " << (link.empty() ? L"<none>" : link) << L"\n";
    }
    return matches.empty() ? 3 : 0;
}

} // namespace

int wmain(int argc, wchar_t* argv[]) {
    if (argc < 2) {
        std::cerr << "Usage: Nexus.VirtualCamera.Control.exe <register|remove|status|diag-on|diag-off>\n";
        return 64;
    }

    const std::wstring cmd(argv[1]);
    if (cmd == L"diag-on") return WriteDiagnosticFlag(true) ? 0 : 1;
    if (cmd == L"diag-off") return WriteDiagnosticFlag(false) ? 0 : 1;

    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (FAILED(hr)) {
        std::cerr << "ERROR: CoInitializeEx failed (hr=0x" << std::hex << hr << std::dec << ").\n";
        return 1;
    }

    hr = MFStartup(MF_VERSION);
    if (FAILED(hr)) {
        std::cerr << "ERROR: MFStartup failed (hr=0x" << std::hex << hr << std::dec << ").\n";
        CoUninitialize();
        return 1;
    }

    int exitCode = 64;
    if (cmd == L"register") {
        exitCode = RegisterCamera();
    } else if (cmd == L"remove") {
        exitCode = RemoveCamera();
    } else if (cmd == L"status") {
        exitCode = PrintStatus();
    } else {
        std::cerr << "Unknown command. Use: register | remove | status | diag-on | diag-off\n";
    }

    MFShutdown();
    CoUninitialize();
    return exitCode;
}

#endif // _WIN32
