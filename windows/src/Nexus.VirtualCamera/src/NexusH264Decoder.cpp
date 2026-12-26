#ifdef _WIN32

#include <algorithm>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <new>
#include <thread>

#include <windows.h>
#include <mfapi.h>
#include <mferror.h>
#include <mfidl.h>
#include <mfobjects.h>
#include <mftransform.h>
#include <codecapi.h>
#include <wmcodecdsp.h>
#include <wrl/client.h>

using Microsoft::WRL::ComPtr;

namespace {

constexpr uint32_t kMaxSupportedWidth = 2560;
constexpr uint32_t kMaxSupportedHeight = 2560;
constexpr uint32_t kMaxAnnexBInputBytes = 2 * 1024 * 1024;
constexpr int kMaxDrainIterations = 8;

struct NexusDecodedFrameInfo {
    uint32_t width;
    uint32_t height;
    uint32_t strideBytes;
    uint32_t payloadBytes;
    int64_t timestampHns;
};

class H264DecoderContext {
public:
    bool Initialize() {
        HRESULT hrCo = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        coInitialized_ = SUCCEEDED(hrCo);

        HRESULT hrMf = MFStartup(MF_VERSION);
        if (FAILED(hrMf)) {
            return false;
        }
        mfStarted_ = true;

        return CreateAndConfigureDecoder();
    }

    ~H264DecoderContext() {
        ReleaseDecoder();
        if (mfStarted_) {
            MFShutdown();
            mfStarted_ = false;
        }
        if (coInitialized_) {
            CoUninitialize();
            coInitialized_ = false;
        }
    }

    void Reset() {
        std::lock_guard<std::mutex> lock(mutex_);
        if (decoder_) {
            decoder_->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
            decoder_->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
            decoder_->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
        }
        outputWidth_ = 0;
        outputHeight_ = 0;
        rawFrameHeight_ = 0;
        outputStride_ = 0;
        outputSampleSize_ = 0;
    }

    int32_t Decode(
        const uint8_t* annexBData,
        uint32_t annexBSize,
        int64_t timestampHns,
        uint8_t* outNv12,
        uint32_t outCapacityBytes,
        NexusDecodedFrameInfo* outInfo) {
        if (!annexBData || annexBSize == 0 || annexBSize > kMaxAnnexBInputBytes || !outNv12 || !outInfo) {
            return -1;
        }
        std::memset(outInfo, 0, sizeof(*outInfo));

        std::lock_guard<std::mutex> lock(mutex_);
        if (!decoder_ && !CreateAndConfigureDecoder()) {
            return -1;
        }

        // Reuse input sample/buffer across frames to avoid per-frame allocations at 1080p30.
        if (!inputSample_ || !inputBuf_ || inputBufCapacity_ < annexBSize) {
            inputSample_.Reset();
            inputBuf_.Reset();
            inputBufCapacity_ = 0;
            HRESULT hrAlloc = MFCreateSample(&inputSample_);
            if (FAILED(hrAlloc)) return -1;
            const DWORD allocCap = std::max<uint32_t>(annexBSize, 256 * 1024);
            hrAlloc = MFCreateMemoryBuffer(allocCap, &inputBuf_);
            if (FAILED(hrAlloc)) {
                inputSample_.Reset();
                return -1;
            }
            inputBufCapacity_ = allocCap;
            inputSample_->AddBuffer(inputBuf_.Get());
        }

        BYTE* ptr = nullptr;
        HRESULT hr = inputBuf_->Lock(&ptr, nullptr, nullptr);
        if (FAILED(hr) || !ptr) return -1;
        std::memcpy(ptr, annexBData, annexBSize);
        inputBuf_->Unlock();
        inputBuf_->SetCurrentLength(annexBSize);
        inputSample_->SetSampleTime(timestampHns);

        // Submit input; if MF_E_NOTACCEPTING, drain output first then retry once.
        bool gotOutput = false;
        int32_t lastDrainResult = 0;
        hr = decoder_->ProcessInput(0, inputSample_.Get(), 0);
        if (hr == MF_E_NOTACCEPTING) {
            lastDrainResult = DrainOutput(outNv12, outCapacityBytes, outInfo, gotOutput);
            if (lastDrainResult == -2) return -2;
            hr = decoder_->ProcessInput(0, inputSample_.Get(), 0);
        }

        if (FAILED(hr)) {
            // Try recovering by recreating the decoder once.
            ReleaseDecoder();
            if (!CreateAndConfigureDecoder()) return -1;
            hr = decoder_->ProcessInput(0, inputSample_.Get(), 0);
            if (FAILED(hr)) return -1;
        }

        // Drain decoder output (keep latest decoded frame if multiple become ready).
        const int32_t drainRc = DrainOutput(outNv12, outCapacityBytes, outInfo, gotOutput);
        if (drainRc == -2) return -2;
        if (gotOutput) return 1;
        return drainRc < 0 ? -1 : 0;
    }

private:
    void ReleaseDecoder() {
        if (decoder_) {
            decoder_->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
            decoder_.Reset();
        }
        inputSample_.Reset();
        inputBuf_.Reset();
        inputBufCapacity_ = 0;
        outputSample_.Reset();
        outputBuf_.Reset();
        outputBufCapacity_ = 0;
        providesSamples_ = false;
        outputWidth_ = 0;
        outputHeight_ = 0;
        rawFrameHeight_ = 0;
        outputStride_ = 0;
        outputSampleSize_ = 0;
    }

    bool CreateAndConfigureDecoder() {
        ComPtr<IMFTransform> mft;
        HRESULT hr = CoCreateInstance(
            CLSID_CMSH264DecoderMFT,
            nullptr,
            CLSCTX_INPROC_SERVER,
            IID_PPV_ARGS(&mft));
        if (FAILED(hr) || !mft) {
            return false;
        }

        // Enable low-latency + multi-threaded decoding when supported by the MFT.
        const uint32_t workerThreads = std::clamp<uint32_t>(std::thread::hardware_concurrency(), 2u, 8u);
        ComPtr<IMFAttributes> attrs;
        if (SUCCEEDED(mft->GetAttributes(&attrs)) && attrs) {
            (void)attrs->SetUINT32(CODECAPI_AVLowLatencyMode, TRUE);
            (void)attrs->SetUINT32(CODECAPI_AVDecNumWorkerThreads, workerThreads);
        }
        ComPtr<ICodecAPI> codecApi;
        if (SUCCEEDED(mft.As(&codecApi)) && codecApi) {
            VARIANT v{};
            v.vt = VT_UI4;
            v.ulVal = workerThreads;
            (void)codecApi->SetValue(&CODECAPI_AVDecNumWorkerThreads, &v);
        }

        // Configure H.264 input type.
        ComPtr<IMFMediaType> inputType;
        hr = MFCreateMediaType(&inputType);
        if (FAILED(hr)) return false;
        if (FAILED(inputType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video))) return false;
        if (FAILED(inputType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264))) return false;
        if (FAILED(mft->SetInputType(0, inputType.Get(), 0))) return false;

        decoder_ = mft;
        if (!ConfigureNv12OutputType()) {
            decoder_.Reset();
            return false;
        }

        decoder_->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        decoder_->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
        return true;
    }

    bool ConfigureNv12OutputType() {
        if (!decoder_) return false;
        bool selected = false;
        for (DWORD idx = 0; ; ++idx) {
            ComPtr<IMFMediaType> candidate;
            HRESULT hr = decoder_->GetOutputAvailableType(0, idx, &candidate);
            if (hr == MF_E_NO_MORE_TYPES || FAILED(hr)) break;

            GUID subtype = GUID_NULL;
            if (SUCCEEDED(candidate->GetGUID(MF_MT_SUBTYPE, &subtype)) && subtype == MFVideoFormat_NV12) {
                if (SUCCEEDED(decoder_->SetOutputType(0, candidate.Get(), 0))) {
                    UpdateOutputMetrics(candidate.Get());
                    selected = true;
                    break;
                }
            }
        }
        if (!selected) return false;

        MFT_OUTPUT_STREAM_INFO streamInfo{};
        if (SUCCEEDED(decoder_->GetOutputStreamInfo(0, &streamInfo))) {
            providesSamples_ = (streamInfo.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
            if (streamInfo.cbSize > outputSampleSize_) {
                outputSampleSize_ = streamInfo.cbSize;
            }
        }
        return true;
    }

    void UpdateOutputMetrics(IMFMediaType* mediaType) {
        UINT32 w = 0, h = 0;
        if (SUCCEEDED(MFGetAttributeSize(mediaType, MF_MT_FRAME_SIZE, &w, &h))) {
            rawFrameHeight_ = h;
            // Check for cropping aperture so encoded macroblock padding (e.g. 1088 vs 1080) is cropped cleanly.
            MFVideoArea area{};
            UINT32 blobSize = 0;
            if (SUCCEEDED(mediaType->GetBlob(MF_MT_MINIMUM_DISPLAY_APERTURE, reinterpret_cast<UINT8*>(&area), sizeof(area), &blobSize)) &&
                blobSize == sizeof(area) && area.Area.cx > 0 && area.Area.cy > 0) {
                outputWidth_ = static_cast<uint32_t>(area.Area.cx);
                outputHeight_ = static_cast<uint32_t>(area.Area.cy);
            } else {
                outputWidth_ = w;
                outputHeight_ = h;
            }
        }

        INT32 defaultStride = 0;
        if (SUCCEEDED(mediaType->GetUINT32(MF_MT_DEFAULT_STRIDE, reinterpret_cast<UINT32*>(&defaultStride))) && defaultStride != 0) {
            outputStride_ = static_cast<uint32_t>(defaultStride > 0 ? defaultStride : -defaultStride);
        } else {
            outputStride_ = outputWidth_;
        }

        UINT32 sampleSize = 0;
        if (SUCCEEDED(mediaType->GetUINT32(MF_MT_SAMPLE_SIZE, &sampleSize)) && sampleSize > 0) {
            outputSampleSize_ = sampleSize;
        } else if (outputWidth_ > 0 && outputHeight_ > 0) {
            outputSampleSize_ = outputStride_ * outputHeight_ * 3 / 2;
        }
    }

    int32_t DrainOutput(
        uint8_t* outNv12,
        uint32_t outCapacityBytes,
        NexusDecodedFrameInfo* outInfo,
        bool& gotOutput) {
        for (int iter = 0; iter < kMaxDrainIterations; ++iter) {
            MFT_OUTPUT_STREAM_INFO streamInfo{};
            if (FAILED(decoder_->GetOutputStreamInfo(0, &streamInfo))) {
                return -1;
            }
            const bool mftProvides = (streamInfo.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) != 0;

            ComPtr<IMFSample> outputSample;
            MFT_OUTPUT_DATA_BUFFER outData{};
            outData.dwStreamID = 0;

            if (!mftProvides) {
                DWORD allocSize = std::max<DWORD>(streamInfo.cbSize, outputSampleSize_);
                if (allocSize == 0) {
                    allocSize = kMaxSupportedWidth * kMaxSupportedHeight * 3 / 2;
                }
                if (!outputSample_ || !outputBuf_ || outputBufCapacity_ < allocSize) {
                    outputSample_.Reset();
                    outputBuf_.Reset();
                    outputBufCapacity_ = 0;
                    HRESULT hrAlloc = MFCreateSample(&outputSample_);
                    if (FAILED(hrAlloc)) return -1;
                    hrAlloc = MFCreateMemoryBuffer(allocSize, &outputBuf_);
                    if (FAILED(hrAlloc)) {
                        outputSample_.Reset();
                        return -1;
                    }
                    outputBufCapacity_ = allocSize;
                    outputSample_->AddBuffer(outputBuf_.Get());
                } else {
                    outputBuf_->SetCurrentLength(0);
                }
                outputSample = outputSample_;
                outData.pSample = outputSample.Get();
            }

            DWORD status = 0;
            HRESULT hr = decoder_->ProcessOutput(0, 1, &outData, &status);

            ComPtr<IMFSample> producedSample;
            if (mftProvides && outData.pSample) {
                producedSample.Attach(outData.pSample);
            } else if (!mftProvides) {
                producedSample = outputSample;
            }
            if (outData.pEvents) {
                outData.pEvents->Release();
            }

            if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) {
                return 0;
            }
            if (hr == MF_E_TRANSFORM_STREAM_CHANGE) {
                if (!ConfigureNv12OutputType()) {
                    return -1;
                }
                continue;
            }
            if (FAILED(hr)) {
                return -1;
            }

            if (!producedSample) {
                continue;
            }

            // Extract current output type dimensions right from the MFT in case aperture changed.
            ComPtr<IMFMediaType> curType;
            if (SUCCEEDED(decoder_->GetOutputCurrentType(0, &curType)) && curType) {
                UpdateOutputMetrics(curType.Get());
            }

            const uint32_t w = outputWidth_ & ~1u;
            const uint32_t h = outputHeight_ & ~1u;
            if (w == 0 || h == 0 || w > kMaxSupportedWidth || h > kMaxSupportedHeight) {
                continue;
            }
            const uint32_t tightPayloadBytes = w * h * 3 / 2;
            if (outCapacityBytes < tightPayloadBytes) {
                outInfo->width = w;
                outInfo->height = h;
                outInfo->strideBytes = w;
                outInfo->payloadBytes = tightPayloadBytes;
                return -2;
            }

            if (CopySampleToTightNv12(producedSample.Get(), w, h, outNv12)) {
                LONGLONG sampleTs = 0;
                producedSample->GetSampleTime(&sampleTs);
                outInfo->width = w;
                outInfo->height = h;
                outInfo->strideBytes = w;
                outInfo->payloadBytes = tightPayloadBytes;
                outInfo->timestampHns = sampleTs;
                gotOutput = true;
            }
        }
        return 0;
    }

    bool CopySampleToTightNv12(IMFSample* sample, uint32_t width, uint32_t height, uint8_t* dst) const {
        ComPtr<IMFMediaBuffer> buf;
        if (FAILED(sample->ConvertToContiguousBuffer(&buf)) || !buf) {
            return false;
        }

        // Prefer IMF2DBuffer if exposed for exact pitch handling.
        ComPtr<IMF2DBuffer> buf2D;
        if (SUCCEEDED(buf.As(&buf2D)) && buf2D) {
            BYTE* scanline0 = nullptr;
            LONG pitch = 0;
            if (SUCCEEDED(buf2D->Lock2D(&scanline0, &pitch)) && scanline0 && pitch > 0) {
                const uint32_t srcStride = static_cast<uint32_t>(pitch);
                const uint32_t sliceHeight2d = (rawFrameHeight_ >= height && rawFrameHeight_ <= height + 64u)
                    ? rawFrameHeight_
                    : height;
                const bool ok = CopyPlanes(scanline0, srcStride, 0, sliceHeight2d, width, height, dst);
                buf2D->Unlock2D();
                return ok;
            }
        }

        BYTE* data = nullptr;
        DWORD curLen = 0;
        if (FAILED(buf->Lock(&data, nullptr, &curLen)) || !data) {
            return false;
        }

        const uint32_t srcStride = (outputStride_ >= width) ? outputStride_ : width;
        // Infer vertical slice height (macroblock-aligned height in decoder buffer, e.g. 1088 for 1080p).
        uint32_t sliceHeight = height;
        if (srcStride > 0 && curLen >= static_cast<DWORD>(srcStride * height * 3 / 2)) {
            const uint32_t inferred = (curLen * 2u) / (srcStride * 3u);
            if (inferred >= height && inferred <= height + 64u) {
                sliceHeight = inferred;
            }
        }

        const bool ok = CopyPlanes(data, srcStride, curLen, sliceHeight, width, height, dst);
        buf->Unlock();
        return ok;
    }

    static bool CopyPlanes(
        const uint8_t* src,
        uint32_t srcStride,
        DWORD totalBytes,
        uint32_t sliceHeight,
        uint32_t width,
        uint32_t height,
        uint8_t* dst) {
        if (srcStride < width) return false;
        const size_t yPlaneOffset = static_cast<size_t>(srcStride) * sliceHeight;
        const size_t needed = yPlaneOffset + static_cast<size_t>(srcStride) * (height / 2);
        if (totalBytes > 0 && totalBytes < needed) {
            // Fall back to unpadded height if buffer is tightly packed at height.
            const size_t tightOffset = static_cast<size_t>(srcStride) * height;
            if (totalBytes < tightOffset + static_cast<size_t>(srcStride) * (height / 2)) {
                return false;
            }
            sliceHeight = height;
        }

        uint8_t* dstY = dst;
        uint8_t* dstUV = dst + static_cast<size_t>(width) * height;
        const uint8_t* srcUV = src + static_cast<size_t>(srcStride) * sliceHeight;

        for (uint32_t row = 0; row < height; ++row) {
            std::memcpy(dstY + static_cast<size_t>(row) * width,
                        src + static_cast<size_t>(row) * srcStride,
                        width);
        }
        const uint32_t uvRows = height / 2;
        for (uint32_t row = 0; row < uvRows; ++row) {
            std::memcpy(dstUV + static_cast<size_t>(row) * width,
                        srcUV + static_cast<size_t>(row) * srcStride,
                        width);
        }
        return true;
    }

    std::mutex mutex_;
    bool coInitialized_ = false;
    bool mfStarted_ = false;
    bool providesSamples_ = false;
    ComPtr<IMFTransform> decoder_;
    ComPtr<IMFSample> inputSample_;
    ComPtr<IMFMediaBuffer> inputBuf_;
    uint32_t inputBufCapacity_ = 0;
    ComPtr<IMFSample> outputSample_;
    ComPtr<IMFMediaBuffer> outputBuf_;
    uint32_t outputBufCapacity_ = 0;
    uint32_t outputWidth_ = 0;
    uint32_t outputHeight_ = 0;
    uint32_t rawFrameHeight_ = 0;
    uint32_t outputStride_ = 0;
    uint32_t outputSampleSize_ = 0;
};

} // namespace

extern "C" {

__declspec(dllexport) void* nexus_h264_decoder_create() {
    auto* ctx = new (std::nothrow) H264DecoderContext();
    if (!ctx) return nullptr;
    if (!ctx->Initialize()) {
        delete ctx;
        return nullptr;
    }
    return ctx;
}

__declspec(dllexport) int32_t nexus_h264_decoder_decode(
    void* handle,
    const uint8_t* annexBData,
    uint32_t annexBSize,
    int64_t timestampHns,
    uint8_t* outNv12,
    uint32_t outCapacityBytes,
    NexusDecodedFrameInfo* outInfo) {
    if (!handle) return -1;
    return static_cast<H264DecoderContext*>(handle)->Decode(
        annexBData, annexBSize, timestampHns, outNv12, outCapacityBytes, outInfo);
}

__declspec(dllexport) void nexus_h264_decoder_reset(void* handle) {
    if (!handle) return;
    static_cast<H264DecoderContext*>(handle)->Reset();
}

__declspec(dllexport) void nexus_h264_decoder_destroy(void* handle) {
    delete static_cast<H264DecoderContext*>(handle);
}

} // extern "C"

#endif // _WIN32
