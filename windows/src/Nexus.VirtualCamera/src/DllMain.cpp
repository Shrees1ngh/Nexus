#ifdef _WIN32

#include <atomic>
#include <cstdint>
#include <ctime>
#include <new>
#include <string>

#include <windows.h>
#include <mfapi.h>
#include <unknwn.h>

#include "NexusMediaSource.h"
#include "NexusMediaSourceActivate.h"
#include "nexus_vcam/NexusGuids.h"

namespace nexus::vcam {

std::atomic<LONG> g_moduleRefCount{0};
HMODULE g_moduleHandle = nullptr;

// Reads cross-process diagnostic mode from HKLM (readable by Frame Server LOCAL SERVICE).
// Defaults to false (standby) when absent, unreadable, or expired.
bool ReadCrossProcessDiagnosticMode() noexcept {
    HKEY key = nullptr;
    LONG status = RegOpenKeyExW(HKEY_LOCAL_MACHINE, kDiagnosticRegKeyPath, 0, KEY_READ, &key);
    if (status != ERROR_SUCCESS || !key) {
        return false;
    }

    DWORD enabled = 0;
    DWORD enabledType = 0;
    DWORD enabledSize = sizeof(enabled);
    status = RegQueryValueExW(
        key,
        kDiagnosticModeValueName,
        nullptr,
        &enabledType,
        reinterpret_cast<BYTE*>(&enabled),
        &enabledSize);
    if (status != ERROR_SUCCESS || enabledType != REG_DWORD || enabled == 0) {
        RegCloseKey(key);
        return false;
    }

    uint64_t expiresUnix = 0;
    DWORD expType = 0;
    DWORD expSize = sizeof(expiresUnix);
    status = RegQueryValueExW(
        key,
        kDiagnosticExpiresValueName,
        nullptr,
        &expType,
        reinterpret_cast<BYTE*>(&expiresUnix),
        &expSize);
    RegCloseKey(key);

    if (status == ERROR_SUCCESS && expType == REG_QWORD && expiresUnix > 0) {
        const auto nowUnix = static_cast<uint64_t>(std::time(nullptr));
        if (nowUnix > expiresUnix) {
            return false; // Expired diagnostic session safely reverts to standby.
        }
    }

    return true;
}

bool WriteCrossProcessDiagnosticMode(bool enabled) noexcept {
    HKEY key = nullptr;
    LONG status = RegCreateKeyExW(
        HKEY_LOCAL_MACHINE,
        kDiagnosticRegKeyPath,
        0,
        nullptr,
        REG_OPTION_NON_VOLATILE,
        KEY_WRITE,
        nullptr,
        &key,
        nullptr);
    if (status != ERROR_SUCCESS || !key) {
        return false;
    }

    const DWORD val = enabled ? 1u : 0u;
    status = RegSetValueExW(
        key,
        kDiagnosticModeValueName,
        0,
        REG_DWORD,
        reinterpret_cast<const BYTE*>(&val),
        sizeof(val));

    if (status == ERROR_SUCCESS) {
        const uint64_t expiresUnix = enabled
            ? (static_cast<uint64_t>(std::time(nullptr)) + kDiagnosticDefaultTtlSeconds)
            : 0ULL;
        status = RegSetValueExW(
            key,
            kDiagnosticExpiresValueName,
            0,
            REG_QWORD,
            reinterpret_cast<const BYTE*>(&expiresUnix),
            sizeof(expiresUnix));
    }

    RegCloseKey(key);
    return status == ERROR_SUCCESS;
}

namespace {

class NexusClassFactory final : public IClassFactory {
public:
    NexusClassFactory() { g_moduleRefCount.fetch_add(1, std::memory_order_relaxed); }
    ~NexusClassFactory() { g_moduleRefCount.fetch_sub(1, std::memory_order_relaxed); }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (riid == __uuidof(IUnknown) || riid == __uuidof(IClassFactory)) {
            *ppv = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    IFACEMETHODIMP_(ULONG) AddRef() override {
        return refCount_.fetch_add(1, std::memory_order_relaxed) + 1;
    }

    IFACEMETHODIMP_(ULONG) Release() override {
        ULONG count = refCount_.fetch_sub(1, std::memory_order_acq_rel) - 1;
        if (count == 0) {
            delete this;
        }
        return count;
    }

    IFACEMETHODIMP CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppvObject) override {
        if (!ppvObject) return E_POINTER;
        *ppvObject = nullptr;
        if (pUnkOuter != nullptr) return CLASS_E_NOAGGREGATION;

        // Windows Camera Frame Server requests IMFActivate (which inherits IMFAttributes)
        // when instantiating a custom media source CLSID.
        NexusMediaSourceActivate* activate = nullptr;
        HRESULT hr = NexusMediaSourceActivate::CreateInstance(&activate);
        if (FAILED(hr)) return hr;

        hr = activate->QueryInterface(riid, ppvObject);
        activate->Release();
        return hr;
    }

    IFACEMETHODIMP LockServer(BOOL fLock) override {
        if (fLock) {
            g_moduleRefCount.fetch_add(1, std::memory_order_relaxed);
        } else {
            g_moduleRefCount.fetch_sub(1, std::memory_order_relaxed);
        }
        return S_OK;
    }

private:
    std::atomic<ULONG> refCount_{1};
};

HRESULT WriteRegistryString(HKEY root, const wchar_t* subKey, const wchar_t* valueName, const wchar_t* value) {
    HKEY key = nullptr;
    LONG status = RegCreateKeyExW(root, subKey, 0, nullptr, REG_OPTION_NON_VOLATILE, KEY_WRITE, nullptr, &key, nullptr);
    if (status != ERROR_SUCCESS) return HRESULT_FROM_WIN32(status);

    const DWORD bytes = static_cast<DWORD>((wcslen(value) + 1) * sizeof(wchar_t));
    status = RegSetValueExW(key, valueName, 0, REG_SZ, reinterpret_cast<const BYTE*>(value), bytes);
    RegCloseKey(key);
    return HRESULT_FROM_WIN32(status);
}

HRESULT RegisterInHklm(const wchar_t* dllPath) {
    const std::wstring clsidKey = std::wstring(L"Software\\Classes\\CLSID\\") + kMediaSourceClsidString;
    const std::wstring inprocKey = clsidKey + L"\\InprocServer32";

    HRESULT hr = WriteRegistryString(HKEY_LOCAL_MACHINE, clsidKey.c_str(), nullptr, kCameraFriendlyName);
    if (FAILED(hr)) return hr;
    hr = WriteRegistryString(HKEY_LOCAL_MACHINE, inprocKey.c_str(), nullptr, dllPath);
    if (FAILED(hr)) return hr;
    return WriteRegistryString(HKEY_LOCAL_MACHINE, inprocKey.c_str(), L"ThreadingModel", L"Both");
}

HRESULT UnregisterInHive(HKEY root) {
    const std::wstring clsidKey = std::wstring(L"Software\\Classes\\CLSID\\") + kMediaSourceClsidString;
    LONG status = RegDeleteTreeW(root, clsidKey.c_str());
    if (status == ERROR_FILE_NOT_FOUND) return S_OK;
    return HRESULT_FROM_WIN32(status);
}

} // namespace
} // namespace nexus::vcam

BOOL APIENTRY DllMain(HMODULE hModule, DWORD ulReasonForCall, LPVOID /*lpReserved*/) {
    if (ulReasonForCall == DLL_PROCESS_ATTACH) {
        nexus::vcam::g_moduleHandle = hModule;
        DisableThreadLibraryCalls(hModule);
    }
    return TRUE;
}

STDAPI DllCanUnloadNow() {
    return (nexus::vcam::g_moduleRefCount.load(std::memory_order_acquire) == 0) ? S_OK : S_FALSE;
}

STDAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, LPVOID* ppv) {
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (rclsid != nexus::vcam::CLSID_NexusVirtualCameraSource) {
        return CLASS_E_CLASSNOTAVAILABLE;
    }

    auto* factory = new (std::nothrow) nexus::vcam::NexusClassFactory();
    if (!factory) return E_OUTOFMEMORY;

    HRESULT hr = factory->QueryInterface(riid, ppv);
    factory->Release();
    return hr;
}

// Frame Server runs under LOCAL SERVICE and cannot reliably activate HKCU-only COM servers.
// Strictly require HKLM registration (Administrator privileges) for virtual camera operation.
STDAPI DllRegisterServer() {
    wchar_t modulePath[MAX_PATH]{};
    DWORD len = GetModuleFileNameW(nexus::vcam::g_moduleHandle, modulePath, MAX_PATH);
    if (len == 0 || len >= MAX_PATH) {
        return HRESULT_FROM_WIN32(GetLastError());
    }
    return nexus::vcam::RegisterInHklm(modulePath);
}

STDAPI DllUnregisterServer() {
    // Clean up HKLM (authoritative) and any legacy HKCU entry if present.
    HRESULT hrLm = nexus::vcam::UnregisterInHive(HKEY_LOCAL_MACHINE);
    (void)nexus::vcam::UnregisterInHive(HKEY_CURRENT_USER);
    return hrLm;
}

extern "C" {

__declspec(dllexport) uint32_t __cdecl NexusVCam_GetAbiVersion() {
    return nexus::vcam::kAbiVersion;
}

__declspec(dllexport) int32_t __cdecl NexusVCam_SetDiagnosticMode(int32_t enabled) {
    return nexus::vcam::WriteCrossProcessDiagnosticMode(enabled != 0) ? 1 : 0;
}

__declspec(dllexport) int32_t __cdecl NexusVCam_GetDiagnosticMode() {
    return nexus::vcam::ReadCrossProcessDiagnosticMode() ? 1 : 0;
}

// 0 = standby, 1 = diagnostic active
__declspec(dllexport) int32_t __cdecl NexusVCam_GetCameraState() {
    return nexus::vcam::ReadCrossProcessDiagnosticMode() ? 1 : 0;
}

} // extern "C"

#endif // _WIN32
