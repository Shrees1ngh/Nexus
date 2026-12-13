#pragma once

#ifdef _WIN32

#include <atomic>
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
#include "nexus_vcam/SharedMemoryFrameProtocol.h"

namespace nexus::vcam {

bool ReadCrossProcessDiagnosticMode() noexcept;
bool WriteCrossProcessDiagnosticMode(bool enabled) noexcept;

class NexusMediaStream;

class NexusMediaSource final : public IMFMediaSourceEx, public IMFGetService, public IKsControl {
public:
    static HRESULT CreateInstance(NexusMediaSource** outSource);
    static HRESULT CreateInstance(IMFAttributes* initAttributes, NexusMediaSource** outSource);

    // IUnknown
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override;
    IFACEMETHODIMP_(ULONG) AddRef() override;
    IFACEMETHODIMP_(ULONG) Release() override;

    // IMFMediaEventGenerator
    IFACEMETHODIMP GetEvent(DWORD dwFlags, IMFMediaEvent** ppEvent) override;
    IFACEMETHODIMP BeginGetEvent(IMFAsyncCallback* pCallback, IUnknown* punkState) override;
    IFACEMETHODIMP EndGetEvent(IMFAsyncResult* pResult, IMFMediaEvent** ppEvent) override;
    IFACEMETHODIMP QueueEvent(MediaEventType met, REFGUID guidExtendedType, HRESULT hrStatus, const PROPVARIANT* pvValue) override;

    // IMFMediaSource
    IFACEMETHODIMP GetCharacteristics(DWORD* pdwCharacteristics) override;
    IFACEMETHODIMP CreatePresentationDescriptor(IMFPresentationDescriptor** ppPresentationDescriptor) override;
    IFACEMETHODIMP Start(IMFPresentationDescriptor* pPresentationDescriptor, const GUID* pguidTimeFormat, const PROPVARIANT* pvarStartPosition) override;
    IFACEMETHODIMP Stop() override;
    IFACEMETHODIMP Pause() override;
    IFACEMETHODIMP Shutdown() override;

    // IMFMediaSourceEx
    IFACEMETHODIMP GetSourceAttributes(IMFAttributes** ppAttributes) override;
    IFACEMETHODIMP GetStreamAttributes(DWORD dwStreamIdentifier, IMFAttributes** ppAttributes) override;
    IFACEMETHODIMP SetD3DManager(IUnknown* pManager) override;

    // IMFGetService
    IFACEMETHODIMP GetService(REFGUID guidService, REFIID riid, LPVOID* ppvObject) override;

    // IKsControl (mandatory for Windows Camera Frame Server custom media sources)
    IFACEMETHODIMP KsProperty(PKSPROPERTY Property, ULONG PropertyLength, LPVOID PropertyData, ULONG DataLength, ULONG* BytesReturned) override;
    IFACEMETHODIMP KsMethod(PKSMETHOD Method, ULONG MethodLength, LPVOID MethodData, ULONG DataLength, ULONG* BytesReturned) override;
    IFACEMETHODIMP KsEvent(PKSEVENT Event, ULONG EventLength, LPVOID EventData, ULONG DataLength, ULONG* BytesReturned) override;

    void SetDiagnosticMode(bool enabled) noexcept;
    bool IsDiagnosticMode() const noexcept;

private:
    NexusMediaSource();
    ~NexusMediaSource();

    HRESULT Initialize(IMFAttributes* initAttributes);
    HRESULT CheckShutdownLocked() const noexcept;

    std::atomic<ULONG> refCount_{1};
    mutable std::mutex mutex_;

    Microsoft::WRL::ComPtr<IMFMediaEventQueue> eventQueue_;
    Microsoft::WRL::ComPtr<IMFPresentationDescriptor> presentationDescriptor_;
    Microsoft::WRL::ComPtr<IMFAttributes> sourceAttributes_;
    Microsoft::WRL::ComPtr<NexusMediaStream> stream_;

    SharedMemoryFrameReader sharedReader_;
    FrameSourceRouter frameRouter_;
    bool isShutdown_ = false;
    bool isStarted_ = false;
    bool streamAnnounced_ = false;
};

} // namespace nexus::vcam

#endif // _WIN32
