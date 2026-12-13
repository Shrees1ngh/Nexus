#include "NexusMediaStream.h"

#ifdef _WIN32

#include <cstring>
#include <new>

#include <mfapi.h>
#include <mferror.h>
#include <mfcaptureengine.h>
#include <ks.h>
#include <ksmedia.h>

#include "NexusMediaSource.h"
#include "nexus_vcam/NexusGuids.h"

namespace nexus::vcam {

HRESULT NexusMediaStream::CreateInstance(
    NexusMediaSource* parent,
    DWORD streamId,
    FrameSourceRouter* frameRouter,
    NexusMediaStream** outStream) {
    if (!parent || !frameRouter || !outStream) return E_POINTER;
    *outStream = nullptr;

    auto* stream = new (std::nothrow) NexusMediaStream(parent, streamId, frameRouter);
    if (!stream) return E_OUTOFMEMORY;

    HRESULT hr = stream->Initialize();
    if (FAILED(hr)) {
        stream->Release();
        return hr;
    }

    *outStream = stream;
    return S_OK;
}

NexusMediaStream::NexusMediaStream(NexusMediaSource* parent, DWORD streamId, FrameSourceRouter* frameRouter)
    : parent_(parent), streamId_(streamId), frameRouter_(frameRouter) {}

NexusMediaStream::~NexusMediaStream() = default;

HRESULT NexusMediaStream::Initialize() {
    HRESULT hr = MFCreateEventQueue(&eventQueue_);
    if (FAILED(hr)) return hr;

    timerCallback_.Attach(new (std::nothrow) TimerCallback(this));
    if (!timerCallback_) return E_OUTOFMEMORY;

    hr = MFCreateAttributes(&attributes_, 4);
    if (FAILED(hr)) return hr;

    hr = attributes_->SetGUID(MF_DEVICESTREAM_STREAM_CATEGORY, PINNAME_VIDEO_CAPTURE);
    if (FAILED(hr)) return hr;
    hr = attributes_->SetUINT32(MF_DEVICESTREAM_STREAM_ID, streamId_);
    if (FAILED(hr)) return hr;
    hr = attributes_->SetUINT32(MF_DEVICESTREAM_FRAMESERVER_SHARED, 1);
    if (FAILED(hr)) return hr;
    // Required so Windows Camera Frame Server recognizes this as a color video capture stream.
    hr = attributes_->SetUINT32(MF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES, MFFrameSourceTypes_Color);
    if (FAILED(hr)) return hr;

    constexpr DWORD kTypeCount = static_cast<DWORD>(kSupportedFormats.size());
    IMFMediaType* mediaTypes[kTypeCount]{};
    DWORD createdCount = 0;
    for (DWORD i = 0; i < kTypeCount; ++i) {
        hr = BuildSupportedMediaType(kSupportedFormats[i], &mediaTypes[i]);
        if (FAILED(hr)) break;
        ++createdCount;
    }

    if (SUCCEEDED(hr)) {
        hr = MFCreateStreamDescriptor(streamId_, createdCount, mediaTypes, &streamDescriptor_);
    }

    if (SUCCEEDED(hr)) {
        Microsoft::WRL::ComPtr<IMFMediaTypeHandler> handler;
        hr = streamDescriptor_->GetMediaTypeHandler(&handler);
        if (SUCCEEDED(hr)) {
            // Prefer 1280x720 @ 30 FPS NV12 as default current media type.
            hr = handler->SetCurrentMediaType(mediaTypes[1]);
        }
    }

    for (DWORD i = 0; i < createdCount; ++i) {
        if (mediaTypes[i]) mediaTypes[i]->Release();
    }
    return hr;
}

HRESULT NexusMediaStream::BuildSupportedMediaType(const VideoFormat& fmt, IMFMediaType** outType) {
    if (!outType) return E_POINTER;
    *outType = nullptr;

    Microsoft::WRL::ComPtr<IMFMediaType> type;
    HRESULT hr = MFCreateMediaType(&type);
    if (FAILED(hr)) return hr;

    const UINT32 stride = fmt.StrideBytes();
    const UINT32 sampleSize = static_cast<UINT32>(fmt.FrameSizeBytes());

    if (SUCCEEDED(hr)) hr = type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    if (SUCCEEDED(hr)) hr = type->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
    if (SUCCEEDED(hr)) hr = type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    if (SUCCEEDED(hr)) hr = type->SetUINT32(MF_MT_ALL_SAMPLES_INDEPENDENT, TRUE);
    if (SUCCEEDED(hr)) hr = type->SetUINT32(MF_MT_DEFAULT_STRIDE, stride);
    if (SUCCEEDED(hr)) hr = type->SetUINT32(MF_MT_SAMPLE_SIZE, sampleSize);
    if (SUCCEEDED(hr)) hr = MFSetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, fmt.width, fmt.height);
    if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(type.Get(), MF_MT_FRAME_RATE, fmt.fpsNumerator, fmt.fpsDenominator);
    if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(type.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);

    if (SUCCEEDED(hr)) {
        *outType = type.Detach();
    }
    return hr;
}

HRESULT NexusMediaStream::CheckShutdownLocked() const noexcept {
    return isShutdown_ ? MF_E_SHUTDOWN : S_OK;
}

int64_t NexusMediaStream::QueryMonotonicHns() const noexcept {
    // Frame Server requires sample timestamps correlated to the current QPC-based MF system clock.
    return static_cast<int64_t>(MFGetSystemTime());
}

IFACEMETHODIMP NexusMediaStream::QueryInterface(REFIID riid, void** ppv) {
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (riid == __uuidof(IUnknown) ||
        riid == __uuidof(IMFMediaEventGenerator) ||
        riid == __uuidof(IMFMediaStream) ||
        riid == __uuidof(IMFMediaStream2)) {
        *ppv = static_cast<IMFMediaStream2*>(this);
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

IFACEMETHODIMP_(ULONG) NexusMediaStream::AddRef() {
    return refCount_.fetch_add(1, std::memory_order_relaxed) + 1;
}

IFACEMETHODIMP_(ULONG) NexusMediaStream::Release() {
    ULONG count = refCount_.fetch_sub(1, std::memory_order_acq_rel) - 1;
    if (count == 0) {
        delete this;
    }
    return count;
}

IFACEMETHODIMP NexusMediaStream::GetEvent(DWORD dwFlags, IMFMediaEvent** ppEvent) {
    Microsoft::WRL::ComPtr<IMFMediaEventQueue> queue;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        HRESULT hr = CheckShutdownLocked();
        if (FAILED(hr)) return hr;
        queue = eventQueue_;
    }
    return queue->GetEvent(dwFlags, ppEvent);
}

IFACEMETHODIMP NexusMediaStream::BeginGetEvent(IMFAsyncCallback* pCallback, IUnknown* punkState) {
    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;
    return eventQueue_->BeginGetEvent(pCallback, punkState);
}

IFACEMETHODIMP NexusMediaStream::EndGetEvent(IMFAsyncResult* pResult, IMFMediaEvent** ppEvent) {
    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;
    return eventQueue_->EndGetEvent(pResult, ppEvent);
}

IFACEMETHODIMP NexusMediaStream::QueueEvent(
    MediaEventType met,
    REFGUID guidExtendedType,
    HRESULT hrStatus,
    const PROPVARIANT* pvValue) {
    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;
    return eventQueue_->QueueEventParamVar(met, guidExtendedType, hrStatus, pvValue);
}

IFACEMETHODIMP NexusMediaStream::GetMediaSource(IMFMediaSource** ppMediaSource) {
    if (!ppMediaSource) return E_POINTER;
    *ppMediaSource = nullptr;
    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;
    if (!parent_) return E_UNEXPECTED;
    return parent_->QueryInterface(IID_PPV_ARGS(ppMediaSource));
}

IFACEMETHODIMP NexusMediaStream::GetStreamDescriptor(IMFStreamDescriptor** ppStreamDescriptor) {
    if (!ppStreamDescriptor) return E_POINTER;
    *ppStreamDescriptor = nullptr;
    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;
    return streamDescriptor_.CopyTo(ppStreamDescriptor);
}

IFACEMETHODIMP NexusMediaStream::SetStreamState(MF_STREAM_STATE value) {
    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;
    if (streamState_ == value) return S_OK;
    if (value == MF_STREAM_STATE_PAUSED) {
        return MF_E_INVALID_STATE_TRANSITION;
    }
    streamState_ = value;
    return S_OK;
}

IFACEMETHODIMP NexusMediaStream::GetStreamState(MF_STREAM_STATE* value) {
    if (!value) return E_POINTER;
    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;
    *value = streamState_;
    return S_OK;
}

IFACEMETHODIMP NexusMediaStream::KsProperty(
    PKSPROPERTY Property,
    ULONG PropertyLength,
    LPVOID /*PropertyData*/,
    ULONG /*DataLength*/,
    ULONG* BytesReturned) {
    if (BytesReturned) *BytesReturned = 0;
    if (!Property || PropertyLength < sizeof(KSPROPERTY)) return E_INVALIDARG;
    return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
}

IFACEMETHODIMP NexusMediaStream::KsMethod(
    PKSMETHOD Method,
    ULONG MethodLength,
    LPVOID /*MethodData*/,
    ULONG /*DataLength*/,
    ULONG* BytesReturned) {
    if (BytesReturned) *BytesReturned = 0;
    if (!Method || MethodLength < sizeof(KSMETHOD)) return E_INVALIDARG;
    return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
}

IFACEMETHODIMP NexusMediaStream::KsEvent(
    PKSEVENT Event,
    ULONG EventLength,
    LPVOID /*EventData*/,
    ULONG /*DataLength*/,
    ULONG* BytesReturned) {
    if (BytesReturned) *BytesReturned = 0;
    if (!Event || EventLength < sizeof(KSEVENT)) return E_INVALIDARG;
    return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
}

HRESULT NexusMediaStream::GetStreamAttributes(IMFAttributes** outAttributes) {
    if (!outAttributes) return E_POINTER;
    *outAttributes = nullptr;
    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;
    return attributes_.CopyTo(outAttributes);
}

HRESULT NexusMediaStream::SetMediaType(IMFMediaType* mediaType) {
    if (!mediaType) return E_POINTER;

    UINT32 w = 0, h = 0, fpsNum = 0, fpsDen = 0;
    GUID subtype = GUID_NULL;
    HRESULT hr = mediaType->GetGUID(MF_MT_SUBTYPE, &subtype);
    if (FAILED(hr) || subtype != MFVideoFormat_NV12) return MF_E_INVALIDMEDIATYPE;

    hr = MFGetAttributeSize(mediaType, MF_MT_FRAME_SIZE, &w, &h);
    if (FAILED(hr)) return MF_E_INVALIDMEDIATYPE;

    hr = MFGetAttributeRatio(mediaType, MF_MT_FRAME_RATE, &fpsNum, &fpsDen);
    if (FAILED(hr)) return MF_E_INVALIDMEDIATYPE;

    VideoFormat candidate{w, h, fpsNum, fpsDen, PixelFormat::NV12};
    if (!IsSupportedVideoFormat(candidate)) {
        return MF_E_INVALIDMEDIATYPE;
    }

    std::lock_guard<std::mutex> lock(mutex_);
    hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;

    activeFormat_ = candidate;
    Microsoft::WRL::ComPtr<IMFMediaTypeHandler> handler;
    hr = streamDescriptor_->GetMediaTypeHandler(&handler);
    if (SUCCEEDED(hr)) {
        hr = handler->SetCurrentMediaType(mediaType);
    }
    return hr;
}

HRESULT NexusMediaStream::Start(const PROPVARIANT* varStartPosition) {
    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;

    CancelScheduledWorkLocked();
    pendingTokens_.clear();
    streamState_ = MF_STREAM_STATE_RUNNING;
    hasStartTime_ = true;
    startTimeHns_ = QueryMonotonicHns();
    nextFrameTimestampHns_ = 0;
    nextDueTimeHns_ = startTimeHns_;

    return eventQueue_->QueueEventParamVar(MEStreamStarted, GUID_NULL, S_OK, varStartPosition);
}

HRESULT NexusMediaStream::Stop() {
    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;

    streamState_ = MF_STREAM_STATE_STOPPED;
    hasStartTime_ = false;
    CancelScheduledWorkLocked();
    pendingTokens_.clear();
    return eventQueue_->QueueEventParamVar(MEStreamStopped, GUID_NULL, S_OK, nullptr);
}

HRESULT NexusMediaStream::Shutdown() {
    Microsoft::WRL::ComPtr<IMFMediaEventQueue> queueToShutdown;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (isShutdown_) return S_OK;
        isShutdown_ = true;
        streamState_ = MF_STREAM_STATE_STOPPED;
        CancelScheduledWorkLocked();
        pendingTokens_.clear();
        parent_ = nullptr;
        queueToShutdown = eventQueue_;
        eventQueue_.Reset();
        streamDescriptor_.Reset();
        attributes_.Reset();
        timerCallback_.Reset();
    }
    if (queueToShutdown) {
        queueToShutdown->Shutdown();
    }
    return S_OK;
}

HRESULT NexusMediaStream::CreateSampleForCurrentFormat(IUnknown* token, IMFSample** outSample) {
    if (!outSample) return E_POINTER;
    *outSample = nullptr;

    const VideoFormat fmt = activeFormat_;
    const DWORD stride = fmt.StrideBytes();
    const DWORD frameBytes = static_cast<DWORD>(fmt.FrameSizeBytes());

    const int64_t nowHns = QueryMonotonicHns();
    // Enforce strictly monotonic QPC-correlated timestamps without drifting far ahead of MFGetSystemTime().
    const int64_t sampleTs = (nowHns > nextFrameTimestampHns_) ? nowHns : nextFrameTimestampHns_;

    Microsoft::WRL::ComPtr<IMFSample> sample;
    HRESULT hr = MFCreateSample(&sample);
    if (FAILED(hr)) return hr;

    Microsoft::WRL::ComPtr<IMFMediaBuffer> buffer;
    hr = MFCreate2DMediaBuffer(fmt.width, fmt.height, MFVideoFormat_NV12.Data1, FALSE, &buffer);
    if (FAILED(hr) || !buffer) {
        hr = MFCreateMemoryBuffer(frameBytes, &buffer);
        if (FAILED(hr)) return hr;
    }

    // Refresh diagnostic control periodically (~every 30 frames / 1s) across processes.
    if (framePollCounter_ % 30u == 0u) {
        frameRouter_->SetDiagnosticMode(ReadCrossProcessDiagnosticMode());
    }
    ++framePollCounter_;

    FrameMetadata meta{};
    bool produced = false;
    DWORD actualLength = frameBytes;

    Microsoft::WRL::ComPtr<IMF2DBuffer> buffer2D;
    if (SUCCEEDED(buffer.As(&buffer2D)) && buffer2D) {
        BYTE* scanline0 = nullptr;
        LONG pitch = 0;
        hr = buffer2D->Lock2D(&scanline0, &pitch);
        if (SUCCEEDED(hr) && scanline0 && pitch >= static_cast<LONG>(fmt.width)) {
            const size_t capacity = static_cast<size_t>(pitch) * fmt.height * 3 / 2;
            produced = frameRouter_->ProduceNextFrame(
                fmt, scanline0, capacity, static_cast<uint32_t>(pitch), sampleTs, meta);
            actualLength = static_cast<DWORD>(capacity);
            buffer2D->Unlock2D();
        } else {
            if (SUCCEEDED(hr)) buffer2D->Unlock2D();
            return FAILED(hr) ? hr : E_FAIL;
        }
    } else {
        BYTE* data = nullptr;
        DWORD maxLen = 0;
        hr = buffer->Lock(&data, &maxLen, nullptr);
        if (FAILED(hr)) return hr;
        produced = frameRouter_->ProduceNextFrame(fmt, data, maxLen, stride, sampleTs, meta);
        buffer->Unlock();
    }

    if (!produced) {
        return E_FAIL;
    }

    nextFrameTimestampHns_ = meta.timestampHns + 1;

    hr = buffer->SetCurrentLength(actualLength);
    if (FAILED(hr)) return hr;
    hr = sample->AddBuffer(buffer.Get());
    if (FAILED(hr)) return hr;
    hr = sample->SetSampleTime(meta.timestampHns);
    if (FAILED(hr)) return hr;
    hr = sample->SetSampleDuration(meta.durationHns);
    if (FAILED(hr)) return hr;

    if (token) {
        hr = sample->SetUnknown(MFSampleExtension_Token, token);
        if (FAILED(hr)) return hr;
    }

    *outSample = sample.Detach();
    return S_OK;
}

IFACEMETHODIMP NexusMediaStream::TimerCallback::QueryInterface(REFIID riid, void** ppv) {
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (riid == __uuidof(IUnknown) || riid == __uuidof(IMFAsyncCallback)) {
        *ppv = static_cast<IMFAsyncCallback*>(this);
        AddRef();
        return S_OK;
    }
    return E_NOINTERFACE;
}

IFACEMETHODIMP_(ULONG) NexusMediaStream::TimerCallback::AddRef() {
    return refCount_.fetch_add(1, std::memory_order_relaxed) + 1;
}

IFACEMETHODIMP_(ULONG) NexusMediaStream::TimerCallback::Release() {
    ULONG count = refCount_.fetch_sub(1, std::memory_order_acq_rel) - 1;
    if (count == 0) delete this;
    return count;
}

IFACEMETHODIMP NexusMediaStream::TimerCallback::GetParameters(DWORD* pdwFlags, DWORD* pdwQueue) {
    if (!pdwFlags || !pdwQueue) return E_POINTER;
    *pdwFlags = 0;
    *pdwQueue = MFASYNC_CALLBACK_QUEUE_MULTITHREADED;
    return S_OK;
}

IFACEMETHODIMP NexusMediaStream::TimerCallback::Invoke(IMFAsyncResult* pAsyncResult) {
    // Keep the owning stream alive for the duration of Invoke via the async result state object.
    Microsoft::WRL::ComPtr<IUnknown> keepAlive;
    if (pAsyncResult) {
        pAsyncResult->GetState(&keepAlive);
    }
    if (keepAlive && owner_) {
        owner_->DeliverScheduledSample();
    }
    return S_OK;
}

void NexusMediaStream::CancelScheduledWorkLocked() noexcept {
    if (timerScheduled_ && scheduledWorkItemKey_ != 0) {
        MFCancelWorkItem(scheduledWorkItemKey_);
    }
    timerScheduled_ = false;
    scheduledWorkItemKey_ = 0;
}

HRESULT NexusMediaStream::ScheduleNextFrameLocked(int64_t nowHns) {
    if (timerScheduled_ || isShutdown_ || streamState_ != MF_STREAM_STATE_RUNNING || !timerCallback_) {
        return S_OK;
    }

    const int64_t frameDurationHns = activeFormat_.FrameDurationHns();
    int64_t delayHns = nextDueTimeHns_ - nowHns;
    int64_t timeoutMs = 0;

    if (delayHns <= 0) {
        // First frame or fell behind schedule: emit immediately and reset deadline
        // to avoid catch-up bursts.
        timeoutMs = 0;
        nextDueTimeHns_ = nowHns + frameDurationHns;
    } else {
        // MFScheduleWorkItemEx expects a negative millisecond offset for relative delays.
        const int64_t ms = (delayHns + 9'999LL) / 10'000LL;
        timeoutMs = -ms;
    }

    Microsoft::WRL::ComPtr<IMFAsyncResult> asyncResult;
    HRESULT hr = MFCreateAsyncResult(nullptr, timerCallback_.Get(), static_cast<IMFMediaStream2*>(this), &asyncResult);
    if (FAILED(hr)) return hr;

    MFWORKITEM_KEY key = 0;
    hr = MFScheduleWorkItemEx(asyncResult.Get(), timeoutMs, &key);
    if (FAILED(hr)) return hr;

    scheduledWorkItemKey_ = key;
    timerScheduled_ = true;
    return S_OK;
}

HRESULT NexusMediaStream::DeliverScheduledSample() {
    Microsoft::WRL::ComPtr<IUnknown> token;
    Microsoft::WRL::ComPtr<IMFMediaEventQueue> queue;
    VideoFormat fmt{};
    {
        std::lock_guard<std::mutex> lock(mutex_);
        timerScheduled_ = false;
        scheduledWorkItemKey_ = 0;

        if (isShutdown_ || streamState_ != MF_STREAM_STATE_RUNNING || pendingTokens_.empty() || !eventQueue_) {
            return S_OK;
        }

        token = pendingTokens_.front();
        pendingTokens_.pop_front();
        queue = eventQueue_;
        fmt = activeFormat_;

        const int64_t nowHns = QueryMonotonicHns();
        const int64_t frameDurationHns = fmt.FrameDurationHns();
        // Advance deadline steadily, clamping if we slipped more than one full frame behind.
        if (nextDueTimeHns_ + frameDurationHns <= nowHns) {
            nextDueTimeHns_ = nowHns + frameDurationHns;
        } else {
            nextDueTimeHns_ += frameDurationHns;
        }
    }

    // Generate the frame outside the lock so Stop/Shutdown/RequestSample never stall.
    Microsoft::WRL::ComPtr<IMFSample> sample;
    HRESULT hr = CreateSampleForCurrentFormat(token.Get(), &sample);
    if (SUCCEEDED(hr) && sample) {
        queue->QueueEventParamUnk(MEMediaSample, GUID_NULL, S_OK, sample.Get());
    } else {
        queue->QueueEventParamVar(MEError, GUID_NULL, hr, nullptr);
    }

    // Schedule next pending request if any remain.
    std::lock_guard<std::mutex> lock(mutex_);
    if (!isShutdown_ && streamState_ == MF_STREAM_STATE_RUNNING && !pendingTokens_.empty()) {
        ScheduleNextFrameLocked(QueryMonotonicHns());
    }
    return S_OK;
}

IFACEMETHODIMP NexusMediaStream::RequestSample(IUnknown* pToken) {
    std::lock_guard<std::mutex> lock(mutex_);
    HRESULT hr = CheckShutdownLocked();
    if (FAILED(hr)) return hr;
    if (streamState_ != MF_STREAM_STATE_RUNNING) {
        return MF_E_INVALIDREQUEST;
    }
    if (pendingTokens_.size() >= kMaxPendingRequests) {
        return MF_E_NOTACCEPTING;
    }

    pendingTokens_.emplace_back(pToken);
    return ScheduleNextFrameLocked(QueryMonotonicHns());
}

} // namespace nexus::vcam

#endif // _WIN32
