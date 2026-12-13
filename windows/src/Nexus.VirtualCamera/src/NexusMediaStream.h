#pragma once

#ifdef _WIN32

#include <atomic>
#include <cstdint>
#include <deque>
#include <mutex>

#include <windows.h>
#include <objbase.h>
#include <unknwn.h>
#include <ks.h>
#include <ksproxy.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfobjects.h>
#include <wrl/client.h>

#include "nexus_vcam/FrameProvider.h"

namespace nexus::vcam {

class NexusMediaSource;

class NexusMediaStream final : public IMFMediaStream2, public IKsControl {
public:
    static HRESULT CreateInstance(
        NexusMediaSource* parent,
        DWORD streamId,
        FrameSourceRouter* frameRouter,
        NexusMediaStream** outStream);

    // IUnknown
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override;
    IFACEMETHODIMP_(ULONG) AddRef() override;
    IFACEMETHODIMP_(ULONG) Release() override;

    // IMFMediaEventGenerator
    IFACEMETHODIMP GetEvent(DWORD dwFlags, IMFMediaEvent** ppEvent) override;
    IFACEMETHODIMP BeginGetEvent(IMFAsyncCallback* pCallback, IUnknown* punkState) override;
    IFACEMETHODIMP EndGetEvent(IMFAsyncResult* pResult, IMFMediaEvent** ppEvent) override;
    IFACEMETHODIMP QueueEvent(MediaEventType met, REFGUID guidExtendedType, HRESULT hrStatus, const PROPVARIANT* pvValue) override;

    // IMFMediaStream
    IFACEMETHODIMP GetMediaSource(IMFMediaSource** ppMediaSource) override;
    IFACEMETHODIMP GetStreamDescriptor(IMFStreamDescriptor** ppStreamDescriptor) override;
    IFACEMETHODIMP RequestSample(IUnknown* pToken) override;

    // IMFMediaStream2
    IFACEMETHODIMP SetStreamState(MF_STREAM_STATE value) override;
    IFACEMETHODIMP GetStreamState(MF_STREAM_STATE* value) override;

    // IKsControl
    IFACEMETHODIMP KsProperty(PKSPROPERTY Property, ULONG PropertyLength, LPVOID PropertyData, ULONG DataLength, ULONG* BytesReturned) override;
    IFACEMETHODIMP KsMethod(PKSMETHOD Method, ULONG MethodLength, LPVOID MethodData, ULONG DataLength, ULONG* BytesReturned) override;
    IFACEMETHODIMP KsEvent(PKSEVENT Event, ULONG EventLength, LPVOID EventData, ULONG DataLength, ULONG* BytesReturned) override;

    // Lifecycle helpers invoked by NexusMediaSource
    HRESULT Start(const PROPVARIANT* varStartPosition);
    HRESULT Stop();
    HRESULT Shutdown();
    HRESULT SetMediaType(IMFMediaType* mediaType);
    HRESULT GetStreamAttributes(IMFAttributes** outAttributes);

private:
    NexusMediaStream(NexusMediaSource* parent, DWORD streamId, FrameSourceRouter* frameRouter);
    ~NexusMediaStream();

    HRESULT Initialize();
    HRESULT BuildSupportedMediaType(const VideoFormat& fmt, IMFMediaType** outType);
    HRESULT CreateSampleForCurrentFormat(IUnknown* token, IMFSample** outSample);
    HRESULT ScheduleNextFrameLocked(int64_t nowHns);
    HRESULT DeliverScheduledSample();
    void CancelScheduledWorkLocked() noexcept;
    HRESULT CheckShutdownLocked() const noexcept;
    int64_t QueryMonotonicHns() const noexcept;

    class TimerCallback final : public IMFAsyncCallback {
    public:
        explicit TimerCallback(NexusMediaStream* owner) : owner_(owner) {}
        IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override;
        IFACEMETHODIMP_(ULONG) AddRef() override;
        IFACEMETHODIMP_(ULONG) Release() override;
        IFACEMETHODIMP GetParameters(DWORD* pdwFlags, DWORD* pdwQueue) override;
        IFACEMETHODIMP Invoke(IMFAsyncResult* pAsyncResult) override;
    private:
        ~TimerCallback() = default;
        std::atomic<ULONG> refCount_{1};
        NexusMediaStream* owner_;
    };

    std::atomic<ULONG> refCount_{1};
    mutable std::mutex mutex_;
    NexusMediaSource* parent_ = nullptr; // Weak back-reference broken on Shutdown; held alive briefly during calls
    DWORD streamId_ = 0;
    FrameSourceRouter* frameRouter_ = nullptr;

    Microsoft::WRL::ComPtr<IMFMediaEventQueue> eventQueue_;
    Microsoft::WRL::ComPtr<IMFStreamDescriptor> streamDescriptor_;
    Microsoft::WRL::ComPtr<IMFAttributes> attributes_;
    Microsoft::WRL::ComPtr<IMFAsyncCallback> timerCallback_;

    VideoFormat activeFormat_ = kSupportedFormats[1]; // Default 1280x720 @ 30 FPS NV12
    MF_STREAM_STATE streamState_ = MF_STREAM_STATE_STOPPED;
    bool isShutdown_ = false;
    bool hasStartTime_ = false;
    int64_t startTimeHns_ = 0;
    int64_t nextFrameTimestampHns_ = 0;
    int64_t nextDueTimeHns_ = 0;
    uint32_t framePollCounter_ = 0;

    static constexpr size_t kMaxPendingRequests = 8;
    std::deque<Microsoft::WRL::ComPtr<IUnknown>> pendingTokens_;
    bool timerScheduled_ = false;
    MFWORKITEM_KEY scheduledWorkItemKey_ = 0;
};

} // namespace nexus::vcam

#endif // _WIN32
