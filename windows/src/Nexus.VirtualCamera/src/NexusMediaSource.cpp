#include "NexusMediaSource.h"

#ifdef _WIN32

#include <new>

#include <mfapi.h>
#include <mferror.h>
#include <mfvirtualcamera.h>

#include "NexusMediaStream.h"
#include "nexus_vcam/NexusGuids.h"

namespace nexus::vcam {

namespace {
constexpr DWORD kPrimaryVideoStreamId = 0;
}

extern std::atomic<LONG> g_moduleRefCount;
extern bool ReadCrossProcessDiagnosticMode() noexcept;
extern bool WriteCrossProcessDiagnosticMode(bool enabled) noexcept;

HRESULT NexusMediaSource::CreateInstance(NexusMediaSource** outSource) {
    return CreateInstance(nullptr, outSource);
}

HRESULT NexusMediaSource::CreateInstance(IMFAttributes* initAttributes, NexusMediaSource** outSource) {
    if (!outSource) return E_POINTER;
    *outSource = nullptr;

    auto* source = new (std::nothrow) NexusMediaSource();
    if (!source) return E_OUTOFMEMORY;

    HRESULT hr = source->Initialize(initAttributes);
    if (FAILED(hr)) {
        source->Release();
        return hr;
    }

    *outSource = source;
    return S_OK;
}

NexusMediaSource::NexusMediaSource() {
    g_moduleRefCount.fetch_add(1, std::memory_order_relaxed);
}

NexusMediaSource::~NexusMediaSource() {
    Shutdown();
    g_moduleRefCount.fetch_sub(1, std::memory_order_relaxed);
}

HRESULT NexusMediaSource::Initialize(IMFAttributes* initAttributes) {
    HRESULT hr = MFCreateEventQueue(&eventQueue_);
    if (FAILED(hr)) return hr;

    hr = MFCreateAttributes(&sourceAttributes_, 8);
    if (FAILED(hr)) return hr;

    if (initAttributes) {
        // Transfer attributes supplied by Frame Server / IMFActivate into the media source.
        (void)initAttributes->CopyAllItems(sourceAttributes_.Get());
    }

    hr = sourceAttributes_->SetString(MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME, kCameraFriendlyName);
    if (FAILED(hr)) return hr;
    hr = sourceAttributes_->SetGUID(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID);
    if (FAILED(hr)) return hr;
    hr = sourceAttributes_->SetUINT32(MF_VIRTUALCAMERA_PROVIDE_ASSOCIATED_CAMERA_SOURCES, 0);
    if (FAILED(hr)) return hr;
    const bool diag = ReadCrossProcessDiagnosticMode();
    hr = sourceAttributes_->SetUINT32(GUID_NexusDiagnosticModeAttr, diag ? 1u : 0u);
    if (FAILED(hr)) return hr;

    frameRouter_.SetDiagnosticMode(diag);
    frameRouter_.SetSharedMemoryReader(&sharedReader_);

    hr = NexusMediaStream::CreateInstance(this, kPrimaryVideoStreamId, &frameRouter_, &stream_);
    if (FAILED(hr)) return hr;

    Microsoft::WRL::ComPtr<IMFStreamDescriptor> streamDesc;
    hr = stream_->GetStreamDescriptor(&streamDesc);
    if (FAILED(hr)) return hr;

    IMFStreamDescriptor* descriptors[1] = {streamDesc.Get()};
    hr = MFCreatePresentationDescriptor(1, descriptors, &presentationDescriptor_);
    if (FAILED(hr)) return hr;

    hr = presentationDescriptor_->SelectStream(0);
    return hr;
}

HRESULT NexusMediaSource::CheckShutdownLocked() const noexcept {
    return isShutdown_ ? MF_E_SHUTDOWN : S_OK;
}

IFACEMETHODIMP NexusMediaSource::QueryInterface(REFIID riid, void** ppv) {
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (riid == __uuidof(IUnknown) ||
        riid == __uuidof(IMFMediaEventGenerator) ||
        riid == __uuidof(IMFMediaSource) ||
        riid == __uuidof(IMFMediaSourceEx)) {
        *ppv = static_cast<IMFMediaSourceEx*>(this);
        AddRef();
        return S_OK;
    }
    if (riid == __uuidof(IMFGetService)) {
        *ppv = static_cast<IMFGetService*>(this);
        AddRef();
        return S_OK;
    }
    if (riid == __uuidof(IKsControl)) {
        *ppv = static_cast<IKsControl*>(this);
        AddRef();
        return S_OK;
    }
    return E_NOINTERFACE;
}

IFACEMETHODIMP_(ULONG) NexusMediaSource::AddRef() {
    return refCount_.fetch_add(1, std::memory_order_relaxed) + 1;
}

IFACEMETHODIMP_(ULONG) NexusMediaSource::Release() {
    ULONG count = refCount_.fetch_sub(1, std::memory_order_acq_rel) - 1;
    if (count == 0) {
        delete this;
    }
    return count;
}

IFACEMETHODIMP NexusMediaSource::GetEvent(DWORD dwFlags, IMFMediaEvent** ppEvent) {
    Microsoft::WRL::ComPtr<IMFMediaEventQueue> queue;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        HRESULT hr = CheckShutdownLocked();
        if (FAILED(hr)) return hr;
        queue = eventQueue_;
    }
    return queue->GetEvent(dwFlags, ppEvent);
}

IFACEMETHODIMP NexusMediaSource::BeginGetEvent(IMFAsyncCallback* pCallback, IUnknown* punkState) {
    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;
    return eventQueue_->BeginGetEvent(pCallback, punkState);
}

IFACEMETHODIMP NexusMediaSource::EndGetEvent(IMFAsyncResult* pResult, IMFMediaEvent** ppEvent) {
    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;
    return eventQueue_->EndGetEvent(pResult, ppEvent);
}

IFACEMETHODIMP NexusMediaSource::QueueEvent(
    MediaEventType met,
    REFGUID guidExtendedType,
    HRESULT hrStatus,
    const PROPVARIANT* pvValue) {
    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;
    return eventQueue_->QueueEventParamVar(met, guidExtendedType, hrStatus, pvValue);
}

IFACEMETHODIMP NexusMediaSource::GetCharacteristics(DWORD* pdwCharacteristics) {
    if (!pdwCharacteristics) return E_POINTER;
    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;
    *pdwCharacteristics = MFMEDIASOURCE_IS_LIVE;
    return S_OK;
}

IFACEMETHODIMP NexusMediaSource::CreatePresentationDescriptor(IMFPresentationDescriptor** ppPresentationDescriptor) {
    if (!ppPresentationDescriptor) return E_POINTER;
    *ppPresentationDescriptor = nullptr;
    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;
    return presentationDescriptor_->Clone(ppPresentationDescriptor);
}

IFACEMETHODIMP NexusMediaSource::Start(
    IMFPresentationDescriptor* pPresentationDescriptor,
    const GUID* pguidTimeFormat,
    const PROPVARIANT* pvarStartPosition) {
    if (!pPresentationDescriptor || !pvarStartPosition) return E_INVALIDARG;
    if (pguidTimeFormat && *pguidTimeFormat != GUID_NULL) return MF_E_UNSUPPORTED_TIME_FORMAT;

    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;

    // Honor media type chosen by the consumer if present on the presentation descriptor.
    BOOL selected = FALSE;
    Microsoft::WRL::ComPtr<IMFStreamDescriptor> sd;
    if (SUCCEEDED(pPresentationDescriptor->GetStreamDescriptorByIndex(0, &selected, &sd)) && selected && sd) {
        Microsoft::WRL::ComPtr<IMFMediaTypeHandler> handler;
        Microsoft::WRL::ComPtr<IMFMediaType> chosenType;
        if (SUCCEEDED(sd->GetMediaTypeHandler(&handler)) &&
            SUCCEEDED(handler->GetCurrentMediaType(&chosenType)) && chosenType) {
            hr = stream_->SetMediaType(chosenType.Get());
            if (FAILED(hr)) return hr;
        }
    }

    // Refresh diagnostic toggle from cross-process HKLM control key.
    const bool diag = ReadCrossProcessDiagnosticMode();
    frameRouter_.SetDiagnosticMode(diag);
    frameRouter_.SetSharedMemoryReader(&sharedReader_);
    sourceAttributes_->SetUINT32(GUID_NexusDiagnosticModeAttr, diag ? 1u : 0u);

    const MediaEventType eventType = isStarted_ ? MESourceSeeked : MESourceStarted;
    hr = eventQueue_->QueueEventParamVar(eventType, GUID_NULL, S_OK, pvarStartPosition);
    if (FAILED(hr)) return hr;

    if (!isStarted_) {
        Microsoft::WRL::ComPtr<IMFMediaStream> baseStream;
        hr = stream_->QueryInterface(IID_PPV_ARGS(&baseStream));
        if (SUCCEEDED(hr)) {
            const MediaEventType streamEvent = streamAnnounced_ ? MEUpdatedStream : MENewStream;
            hr = eventQueue_->QueueEventParamUnk(streamEvent, GUID_NULL, S_OK, baseStream.Get());
            if (SUCCEEDED(hr)) {
                streamAnnounced_ = true;
            }
        }
        if (FAILED(hr)) return hr;
    }

    isStarted_ = true;
    return stream_->Start(pvarStartPosition);
}

IFACEMETHODIMP NexusMediaSource::Stop() {
    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;

    isStarted_ = false;
    if (stream_) {
        stream_->Stop();
    }
    return eventQueue_->QueueEventParamVar(MESourceStopped, GUID_NULL, S_OK, nullptr);
}

IFACEMETHODIMP NexusMediaSource::Pause() {
    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;
    // Live virtual camera does not support paused playback.
    return MF_E_INVALID_STATE_TRANSITION;
}

IFACEMETHODIMP NexusMediaSource::Shutdown() {
    Microsoft::WRL::ComPtr<NexusMediaStream> streamToShutdown;
    Microsoft::WRL::ComPtr<IMFMediaEventQueue> queueToShutdown;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (isShutdown_) return S_OK;
        isShutdown_ = true;
        isStarted_ = false;
        streamToShutdown = stream_;
        queueToShutdown = eventQueue_;
        stream_.Reset();
        presentationDescriptor_.Reset();
        sourceAttributes_.Reset();
        eventQueue_.Reset();
    }

    if (streamToShutdown) {
        streamToShutdown->Shutdown();
    }
    if (queueToShutdown) {
        queueToShutdown->Shutdown();
    }
    frameRouter_.SetSharedMemoryReader(nullptr);
    sharedReader_.Close();
    frameRouter_.Reset();
    return S_OK;
}

IFACEMETHODIMP NexusMediaSource::GetSourceAttributes(IMFAttributes** ppAttributes) {
    if (!ppAttributes) return E_POINTER;
    *ppAttributes = nullptr;
    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;
    return sourceAttributes_.CopyTo(ppAttributes);
}

IFACEMETHODIMP NexusMediaSource::GetStreamAttributes(DWORD dwStreamIdentifier, IMFAttributes** ppAttributes) {
    if (!ppAttributes) return E_POINTER;
    *ppAttributes = nullptr;
    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;
    if (dwStreamIdentifier != kPrimaryVideoStreamId || !stream_) {
        return E_INVALIDARG;
    }
    return stream_->GetStreamAttributes(ppAttributes);
}

IFACEMETHODIMP NexusMediaSource::SetD3DManager(IUnknown* /*pManager*/) {
    // Software NV12 buffers are produced for the foundation milestone; GPU surface sharing is reserved.
    return S_OK;
}

IFACEMETHODIMP NexusMediaSource::GetService(REFGUID /*guidService*/, REFIID /*riid*/, LPVOID* ppvObject) {
    if (!ppvObject) return E_POINTER;
    *ppvObject = nullptr;
    return MF_E_UNSUPPORTED_SERVICE;
}

IFACEMETHODIMP NexusMediaSource::KsProperty(
    PKSPROPERTY Property,
    ULONG PropertyLength,
    LPVOID /*PropertyData*/,
    ULONG /*DataLength*/,
    ULONG* BytesReturned) {
    if (BytesReturned) *BytesReturned = 0;
    if (!Property || PropertyLength < sizeof(KSPROPERTY)) return E_INVALIDARG;
    return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
}

IFACEMETHODIMP NexusMediaSource::KsMethod(
    PKSMETHOD Method,
    ULONG MethodLength,
    LPVOID /*MethodData*/,
    ULONG /*DataLength*/,
    ULONG* BytesReturned) {
    if (BytesReturned) *BytesReturned = 0;
    if (!Method || MethodLength < sizeof(KSMETHOD)) return E_INVALIDARG;
    return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
}

IFACEMETHODIMP NexusMediaSource::KsEvent(
    PKSEVENT Event,
    ULONG EventLength,
    LPVOID /*EventData*/,
    ULONG /*DataLength*/,
    ULONG* BytesReturned) {
    if (BytesReturned) *BytesReturned = 0;
    if (!Event || EventLength < sizeof(KSEVENT)) return E_INVALIDARG;
    return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
}

void NexusMediaSource::SetDiagnosticMode(bool enabled) noexcept {
    WriteCrossProcessDiagnosticMode(enabled);
    frameRouter_.SetDiagnosticMode(enabled);
}

bool NexusMediaSource::IsDiagnosticMode() const noexcept {
    return ReadCrossProcessDiagnosticMode();
}

} // namespace nexus::vcam

#endif // _WIN32
