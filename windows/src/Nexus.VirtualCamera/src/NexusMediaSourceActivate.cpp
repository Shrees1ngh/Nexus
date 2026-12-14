#include "NexusMediaSourceActivate.h"

#ifdef _WIN32

#include <new>

#include "NexusMediaSource.h"
#include "nexus_vcam/NexusGuids.h"

namespace nexus::vcam {

extern std::atomic<LONG> g_moduleRefCount;

HRESULT NexusMediaSourceActivate::CreateInstance(NexusMediaSourceActivate** outActivate) {
    if (!outActivate) return E_POINTER;
    *outActivate = nullptr;

    auto* activate = new (std::nothrow) NexusMediaSourceActivate();
    if (!activate) return E_OUTOFMEMORY;

    HRESULT hr = activate->Initialize();
    if (FAILED(hr)) {
        activate->Release();
        return hr;
    }

    *outActivate = activate;
    return S_OK;
}

NexusMediaSourceActivate::NexusMediaSourceActivate() {
    g_moduleRefCount.fetch_add(1, std::memory_order_relaxed);
}

NexusMediaSourceActivate::~NexusMediaSourceActivate() {
    // Per the IMFActivate contract, releasing/destroying an activation object MUST NOT
    // call ShutdownObject() on a media source that a consumer (such as Windows Camera
    // Frame Server) may still hold. Detach only releases our cached reference.
    DetachObject();
    g_moduleRefCount.fetch_sub(1, std::memory_order_relaxed);
}

HRESULT NexusMediaSourceActivate::Initialize() {
    HRESULT hr = MFCreateAttributes(&attributes_, 8);
    if (FAILED(hr)) return hr;
    hr = attributes_->SetString(MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME, kCameraFriendlyName);
    if (FAILED(hr)) return hr;
    return attributes_->SetGUID(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID);
}

IFACEMETHODIMP NexusMediaSourceActivate::QueryInterface(REFIID riid, void** ppv) {
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (riid == __uuidof(IUnknown) ||
        riid == __uuidof(IMFAttributes) ||
        riid == __uuidof(IMFActivate)) {
        *ppv = static_cast<IMFActivate*>(this);
        AddRef();
        return S_OK;
    }
    return E_NOINTERFACE;
}

IFACEMETHODIMP_(ULONG) NexusMediaSourceActivate::AddRef() {
    return refCount_.fetch_add(1, std::memory_order_relaxed) + 1;
}

IFACEMETHODIMP_(ULONG) NexusMediaSourceActivate::Release() {
    ULONG count = refCount_.fetch_sub(1, std::memory_order_acq_rel) - 1;
    if (count == 0) {
        delete this;
    }
    return count;
}

IFACEMETHODIMP NexusMediaSourceActivate::ActivateObject(REFIID riid, void** ppv) {
    if (!ppv) return E_POINTER;
    *ppv = nullptr;

    std::lock_guard<std::mutex> lock(mutex_);
    if (!source_) {
        NexusMediaSource* created = nullptr;
        HRESULT hr = NexusMediaSource::CreateInstance(attributes_.Get(), &created);
        if (FAILED(hr)) return hr;
        source_.Attach(created);
    }

    return source_->QueryInterface(riid, ppv);
}

IFACEMETHODIMP NexusMediaSourceActivate::ShutdownObject() {
    Microsoft::WRL::ComPtr<NexusMediaSource> toShutdown;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        toShutdown = source_;
        source_.Reset();
    }
    if (toShutdown) {
        return toShutdown->Shutdown();
    }
    return S_OK;
}

IFACEMETHODIMP NexusMediaSourceActivate::DetachObject() {
    std::lock_guard<std::mutex> lock(mutex_);
    source_.Reset();
    return S_OK;
}

// Forwarded IMFAttributes methods
IFACEMETHODIMP NexusMediaSourceActivate::GetItem(REFGUID k, PROPVARIANT* v) { return attributes_->GetItem(k, v); }
IFACEMETHODIMP NexusMediaSourceActivate::GetItemType(REFGUID k, MF_ATTRIBUTE_TYPE* t) { return attributes_->GetItemType(k, t); }
IFACEMETHODIMP NexusMediaSourceActivate::CompareItem(REFGUID k, REFPROPVARIANT v, BOOL* r) { return attributes_->CompareItem(k, v, r); }
IFACEMETHODIMP NexusMediaSourceActivate::Compare(IMFAttributes* t, MF_ATTRIBUTES_MATCH_TYPE m, BOOL* r) { return attributes_->Compare(t, m, r); }
IFACEMETHODIMP NexusMediaSourceActivate::GetUINT32(REFGUID k, UINT32* v) { return attributes_->GetUINT32(k, v); }
IFACEMETHODIMP NexusMediaSourceActivate::GetUINT64(REFGUID k, UINT64* v) { return attributes_->GetUINT64(k, v); }
IFACEMETHODIMP NexusMediaSourceActivate::GetDouble(REFGUID k, double* v) { return attributes_->GetDouble(k, v); }
IFACEMETHODIMP NexusMediaSourceActivate::GetGUID(REFGUID k, GUID* v) { return attributes_->GetGUID(k, v); }
IFACEMETHODIMP NexusMediaSourceActivate::GetStringLength(REFGUID k, UINT32* l) { return attributes_->GetStringLength(k, l); }
IFACEMETHODIMP NexusMediaSourceActivate::GetString(REFGUID k, LPWSTR s, UINT32 b, UINT32* l) { return attributes_->GetString(k, s, b, l); }
IFACEMETHODIMP NexusMediaSourceActivate::GetAllocatedString(REFGUID k, LPWSTR* s, UINT32* l) { return attributes_->GetAllocatedString(k, s, l); }
IFACEMETHODIMP NexusMediaSourceActivate::GetBlobSize(REFGUID k, UINT32* s) { return attributes_->GetBlobSize(k, s); }
IFACEMETHODIMP NexusMediaSourceActivate::GetBlob(REFGUID k, UINT8* b, UINT32 s, UINT32* o) { return attributes_->GetBlob(k, b, s, o); }
IFACEMETHODIMP NexusMediaSourceActivate::GetAllocatedBlob(REFGUID k, UINT8** b, UINT32* s) { return attributes_->GetAllocatedBlob(k, b, s); }
IFACEMETHODIMP NexusMediaSourceActivate::GetUnknown(REFGUID k, REFIID r, LPVOID* p) { return attributes_->GetUnknown(k, r, p); }
IFACEMETHODIMP NexusMediaSourceActivate::SetItem(REFGUID k, REFPROPVARIANT v) { return attributes_->SetItem(k, v); }
IFACEMETHODIMP NexusMediaSourceActivate::DeleteItem(REFGUID k) { return attributes_->DeleteItem(k); }
IFACEMETHODIMP NexusMediaSourceActivate::DeleteAllItems() { return attributes_->DeleteAllItems(); }
IFACEMETHODIMP NexusMediaSourceActivate::SetUINT32(REFGUID k, UINT32 v) { return attributes_->SetUINT32(k, v); }
IFACEMETHODIMP NexusMediaSourceActivate::SetUINT64(REFGUID k, UINT64 v) { return attributes_->SetUINT64(k, v); }
IFACEMETHODIMP NexusMediaSourceActivate::SetDouble(REFGUID k, double v) { return attributes_->SetDouble(k, v); }
IFACEMETHODIMP NexusMediaSourceActivate::SetGUID(REFGUID k, REFGUID v) { return attributes_->SetGUID(k, v); }
IFACEMETHODIMP NexusMediaSourceActivate::SetString(REFGUID k, LPCWSTR v) { return attributes_->SetString(k, v); }
IFACEMETHODIMP NexusMediaSourceActivate::SetBlob(REFGUID k, const UINT8* b, UINT32 s) { return attributes_->SetBlob(k, b, s); }
IFACEMETHODIMP NexusMediaSourceActivate::SetUnknown(REFGUID k, IUnknown* u) { return attributes_->SetUnknown(k, u); }
IFACEMETHODIMP NexusMediaSourceActivate::LockStore() { return attributes_->LockStore(); }
IFACEMETHODIMP NexusMediaSourceActivate::UnlockStore() { return attributes_->UnlockStore(); }
IFACEMETHODIMP NexusMediaSourceActivate::GetCount(UINT32* c) { return attributes_->GetCount(c); }
IFACEMETHODIMP NexusMediaSourceActivate::GetItemByIndex(UINT32 i, GUID* k, PROPVARIANT* v) { return attributes_->GetItemByIndex(i, k, v); }
IFACEMETHODIMP NexusMediaSourceActivate::CopyAllItems(IMFAttributes* d) { return attributes_->CopyAllItems(d); }

} // namespace nexus::vcam

#endif // _WIN32
