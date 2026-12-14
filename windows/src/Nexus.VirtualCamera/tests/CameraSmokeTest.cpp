#ifdef _WIN32

#include <atomic>
#include <chrono>
#include <cstdint>
#include <cstring>
#include <iostream>
#include <mutex>
#include <string>
#include <vector>

#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfobjects.h>
#include <mfreadwrite.h>
#include <wrl/client.h>

#include "nexus_vcam/FrameProvider.h"
#include "nexus_vcam/NexusGuids.h"

using Microsoft::WRL::ComPtr;

namespace {

class AsyncReaderCallback final : public IMFSourceReaderCallback {
public:
    explicit AsyncReaderCallback(HANDLE doneEvent, int targetSamples, size_t expectedBytes)
        : doneEvent_(doneEvent), targetSamples_(targetSamples), expectedBytes_(expectedBytes) {}

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (riid == __uuidof(IUnknown) || riid == __uuidof(IMFSourceReaderCallback)) {
            *ppv = static_cast<IMFSourceReaderCallback*>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    IFACEMETHODIMP_(ULONG) AddRef() override { return refCount_.fetch_add(1) + 1; }
    IFACEMETHODIMP_(ULONG) Release() override {
        ULONG c = refCount_.fetch_sub(1) - 1;
        if (c == 0) delete this;
        return c;
    }

    void SetReader(IMFSourceReader* reader) { reader_ = reader; }

    IFACEMETHODIMP OnReadSample(
        HRESULT hrStatus,
        DWORD /*dwStreamIndex*/,
        DWORD dwStreamFlags,
        LONGLONG llTimestamp,
        IMFSample* pSample) override {
        std::lock_guard<std::mutex> lock(mutex_);
        ++callbackCount_;

        if (FAILED(hrStatus)) {
            lastError_ = hrStatus;
            std::cerr << "  Callback error hr=0x" << std::hex << hrStatus
                      << ", flags=0x" << dwStreamFlags << std::dec << "\n";
            SetEvent(doneEvent_);
            return S_OK;
        }

        if (dwStreamFlags & MF_SOURCE_READERF_STREAMTICK) {
            ++streamTicks_;
        }

        if (pSample) {
            ComPtr<IMFMediaBuffer> buf;
            if (SUCCEEDED(pSample->ConvertToContiguousBuffer(&buf)) && buf) {
                BYTE* ptr = nullptr;
                DWORD curLen = 0;
                if (SUCCEEDED(buf->Lock(&ptr, nullptr, &curLen))) {
                    if (curLen >= expectedBytes_) {
                        if (samplesReceived_ == 0) {
                            firstFrame_.assign(ptr, ptr + expectedBytes_);
                            firstTopLeftLuma_ = ptr[0];
                            firstCenterLuma_ = ptr[expectedBytes_ / 3]; // ~center of Y plane
                            firstTimestamp_ = llTimestamp;
                        } else if (!framesChanged_ && std::memcmp(firstFrame_.data(), ptr, expectedBytes_) != 0) {
                            framesChanged_ = true;
                        }
                        if (prevTimestamp_ >= 0) {
                            const LONGLONG delta = llTimestamp - prevTimestamp_;
                            if (delta <= 0) {
                                nonMonotonic_ = true;
                            } else {
                                if (minDeltaHns_ < 0 || delta < minDeltaHns_) minDeltaHns_ = delta;
                                if (delta > maxDeltaHns_) maxDeltaHns_ = delta;
                                sumDeltaHns_ += delta;
                                ++deltaCount_;
                            }
                        }
                        prevTimestamp_ = llTimestamp;
                        ++samplesReceived_;
                    }
                    buf->Unlock();
                }
            }
        }

        if (samplesReceived_ >= targetSamples_ || (dwStreamFlags & MF_SOURCE_READERF_ENDOFSTREAM)) {
            SetEvent(doneEvent_);
            return S_OK;
        }

        if (reader_) {
            HRESULT reqHr = reader_->ReadSample(
                static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM),
                0, nullptr, nullptr, nullptr, nullptr);
            if (FAILED(reqHr)) {
                lastError_ = reqHr;
                SetEvent(doneEvent_);
            }
        }
        return S_OK;
    }

    IFACEMETHODIMP OnFlush(DWORD) override { return S_OK; }
    IFACEMETHODIMP OnEvent(DWORD, IMFMediaEvent*) override { return S_OK; }

    int SamplesReceived() const { return samplesReceived_; }
    int StreamTicks() const { return streamTicks_; }
    int CallbackCount() const { return callbackCount_; }
    bool FramesChanged() const { return framesChanged_; }
    bool NonMonotonic() const { return nonMonotonic_; }
    uint8_t FirstSampleLumaCenter() const { return firstCenterLuma_; }
    uint8_t FirstSampleLumaTopLeft() const { return firstTopLeftLuma_; }
    LONGLONG FirstTimestamp() const { return firstTimestamp_; }
    LONGLONG LastTimestamp() const { return prevTimestamp_; }
    double MinIntervalMs() const { return minDeltaHns_ >= 0 ? static_cast<double>(minDeltaHns_) / 10'000.0 : 0.0; }
    double AvgIntervalMs() const { return deltaCount_ > 0 ? (static_cast<double>(sumDeltaHns_) / static_cast<double>(deltaCount_)) / 10'000.0 : 0.0; }
    double MaxIntervalMs() const { return maxDeltaHns_ >= 0 ? static_cast<double>(maxDeltaHns_) / 10'000.0 : 0.0; }
    HRESULT LastError() const { return lastError_; }

private:
    ~AsyncReaderCallback() = default;

    std::atomic<ULONG> refCount_{1};
    std::mutex mutex_;
    HANDLE doneEvent_;
    IMFSourceReader* reader_ = nullptr;
    int targetSamples_;
    size_t expectedBytes_;
    int samplesReceived_ = 0;
    int streamTicks_ = 0;
    int callbackCount_ = 0;
    bool framesChanged_ = false;
    bool nonMonotonic_ = false;
    LONGLONG firstTimestamp_ = -1;
    LONGLONG prevTimestamp_ = -1;
    LONGLONG minDeltaHns_ = -1;
    LONGLONG maxDeltaHns_ = -1;
    LONGLONG sumDeltaHns_ = 0;
    int deltaCount_ = 0;
    HRESULT lastError_ = S_OK;
    uint8_t firstTopLeftLuma_ = 0;
    uint8_t firstCenterLuma_ = 0;
    std::vector<uint8_t> firstFrame_;
};

int FindAndActivateNexusCamera(ComPtr<IMFMediaSource>& outSource, std::wstring& outName) {
    ComPtr<IMFAttributes> attrs;
    HRESULT hr = MFCreateAttributes(&attrs, 1);
    if (FAILED(hr)) return 1;
    hr = attrs->SetGUID(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID);
    if (FAILED(hr)) return 1;

    IMFActivate** devices = nullptr;
    UINT32 count = 0;
    hr = MFEnumDeviceSources(attrs.Get(), &devices, &count);
    if (FAILED(hr)) return 1;

    const std::wstring prefix(nexus::vcam::kCameraFriendlyName);
    int foundIdx = -1;
    for (UINT32 i = 0; i < count; ++i) {
        if (!devices[i]) continue;
        WCHAR* name = nullptr;
        UINT32 nameLen = 0;
        if (SUCCEEDED(devices[i]->GetAllocatedString(MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME, &name, &nameLen)) && name) {
            if (std::wstring(name).rfind(prefix, 0) == 0 && foundIdx < 0) {
                foundIdx = static_cast<int>(i);
                outName = name;
            }
            CoTaskMemFree(name);
        }
    }

    int rc = 0;
    if (foundIdx < 0) {
        std::cerr << "FAIL: Nexus Virtual Camera was not enumerated by Media Foundation.\n";
        rc = 2;
    } else {
        hr = devices[foundIdx]->ActivateObject(IID_PPV_ARGS(&outSource));
        if (FAILED(hr)) {
            std::cerr << "FAIL: ActivateObject failed (hr=0x" << std::hex << hr << std::dec << ").\n";
            rc = 3;
        }
    }

    for (UINT32 i = 0; i < count; ++i) {
        if (devices[i]) devices[i]->Release();
    }
    CoTaskMemFree(devices);
    return rc;
}

bool ValidateFormatAsync(
    IMFMediaSource* source,
    const nexus::vcam::VideoFormat& fmt,
    int sampleCount,
    bool expectDiagnosticAnimation,
    DWORD timeoutMs) {
    HANDLE doneEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!doneEvent) return false;

    auto* cb = new AsyncReaderCallback(doneEvent, sampleCount, fmt.FrameSizeBytes());
    ComPtr<IMFAttributes> readerAttrs;
    HRESULT hr = MFCreateAttributes(&readerAttrs, 1);
    if (SUCCEEDED(hr)) {
        hr = readerAttrs->SetUnknown(MF_SOURCE_READER_ASYNC_CALLBACK, cb);
    }

    ComPtr<IMFSourceReader> reader;
    if (SUCCEEDED(hr)) {
        hr = MFCreateSourceReaderFromMediaSource(source, readerAttrs.Get(), &reader);
    }
    if (FAILED(hr) || !reader) {
        std::cerr << "FAIL: MFCreateSourceReaderFromMediaSource failed (hr=0x" << std::hex << hr << std::dec << ").\n";
        cb->Release();
        CloseHandle(doneEvent);
        return false;
    }

    cb->SetReader(reader.Get());

    ComPtr<IMFMediaType> type;
    hr = MFCreateMediaType(&type);
    if (SUCCEEDED(hr)) hr = type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    if (SUCCEEDED(hr)) hr = type->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
    if (SUCCEEDED(hr)) hr = MFSetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, fmt.width, fmt.height);
    if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(type.Get(), MF_MT_FRAME_RATE, fmt.fpsNumerator, fmt.fpsDenominator);
    if (SUCCEEDED(hr)) {
        hr = reader->SetCurrentMediaType(static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), nullptr, type.Get());
    }
    if (FAILED(hr)) {
        std::cerr << "FAIL: SetCurrentMediaType failed for " << fmt.width << "x" << fmt.height
                  << " (hr=0x" << std::hex << hr << std::dec << ").\n";
        cb->SetReader(nullptr);
        cb->Release();
        CloseHandle(doneEvent);
        return false;
    }

    const auto t0 = std::chrono::steady_clock::now();
    hr = reader->ReadSample(static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), 0, nullptr, nullptr, nullptr, nullptr);
    if (FAILED(hr)) {
        std::cerr << "FAIL: Initial async ReadSample failed (hr=0x" << std::hex << hr << std::dec << ").\n";
        cb->SetReader(nullptr);
        cb->Release();
        CloseHandle(doneEvent);
        return false;
    }

    DWORD waitResult = WaitForSingleObject(doneEvent, timeoutMs);
    const auto elapsedMs = std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::steady_clock::now() - t0).count();

    cb->SetReader(nullptr);

    bool ok = false;
    if (waitResult == WAIT_TIMEOUT) {
        std::cerr << "FAIL: Capture timed out after " << timeoutMs << "ms for " << fmt.width << "x" << fmt.height
                  << " (callbacks=" << cb->CallbackCount()
                  << ", streamTicks=" << cb->StreamTicks()
                  << ", samples=" << cb->SamplesReceived() << ").\n";
    } else if (FAILED(cb->LastError())) {
        std::cerr << "FAIL: Async capture reported hr=0x" << std::hex << cb->LastError() << std::dec << ".\n";
    } else if (cb->SamplesReceived() < sampleCount) {
        std::cerr << "FAIL: Only received " << cb->SamplesReceived() << "/" << sampleCount << " samples.\n";
    } else if (cb->NonMonotonic()) {
        std::cerr << "FAIL: Non-monotonic timestamps detected.\n";
    } else if (expectDiagnosticAnimation && !cb->FramesChanged()) {
        std::cerr << "FAIL: Expected animated diagnostic frames to differ.\n";
    } else {
        double fps = elapsedMs > 0 ? (cb->SamplesReceived() * 1000.0) / static_cast<double>(elapsedMs) : 0.0;
        std::cout << "PASS: Captured " << cb->SamplesReceived() << " NV12 samples at "
                  << fmt.width << "x" << fmt.height << "@30fps in " << elapsedMs << "ms (~"
                  << fps << " fps, interval ms min/avg/max="
                  << cb->MinIntervalMs() << "/" << cb->AvgIntervalMs() << "/" << cb->MaxIntervalMs()
                  << ", ticks=" << cb->StreamTicks()
                  << ", yTopLeft=" << static_cast<int>(cb->FirstSampleLumaTopLeft())
                  << ", yCenter=" << static_cast<int>(cb->FirstSampleLumaCenter())
                  << (cb->FramesChanged() ? ", animated" : ", standby/static") << ").\n";
        ok = true;
    }

    cb->Release();
    CloseHandle(doneEvent);
    return ok;
}

} // namespace

int wmain(int argc, wchar_t* argv[]) {
    bool expectDiagnostic = false;
    int targetSamples = 15;
    for (int i = 1; i < argc; ++i) {
        const std::wstring arg(argv[i]);
        if (arg == L"--expect-diagnostic") expectDiagnostic = true;
        if (arg == L"--samples" && i + 1 < argc) targetSamples = std::stoi(argv[++i]);
    }

    if (FAILED(CoInitializeEx(nullptr, COINIT_MULTITHREADED)) || FAILED(MFStartup(MF_VERSION))) {
        std::cerr << "FAIL: Could not initialize COM/Media Foundation.\n";
        return 1;
    }

    // Test 1280x720 first as primary target, then 640x480 and 1920x1080.
    // Activate a fresh IMFMediaSource per resolution because releasing IMFSourceReader
    // shuts down the source it owns (this also validates repeated open/close!).
    const nexus::vcam::VideoFormat order[] = {
        nexus::vcam::kSupportedFormats[1],
        nexus::vcam::kSupportedFormats[0],
        nexus::vcam::kSupportedFormats[2],
    };
    int rc = 0;
    for (const auto& fmt : order) {
        ComPtr<IMFMediaSource> source;
        std::wstring friendlyName;
        rc = FindAndActivateNexusCamera(source, friendlyName);
        if (rc != 0) break;
        if (fmt == order[0]) {
            std::wcout << L"Activated: " << friendlyName << L"\n";
        }
        const bool ok = ValidateFormatAsync(source.Get(), fmt, targetSamples, expectDiagnostic, 15000);
        source->Shutdown();
        if (!ok) {
            rc = 5;
            break;
        }
    }

    MFShutdown();
    CoUninitialize();
    return rc;
}

#endif // _WIN32
