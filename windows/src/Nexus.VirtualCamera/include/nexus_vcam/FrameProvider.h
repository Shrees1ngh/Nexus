#pragma once

#include <array>
#include <cstddef>
#include <cstdint>
#include <mutex>
#include <string>
#include <vector>

namespace nexus::vcam {

enum class PixelFormat : uint32_t {
    Unknown = 0,
    NV12 = 1, // Primary format: Y plane (W*H) + interleaved UV plane (W*H/2)
};

enum class FrameSourceKind : uint32_t {
    Standby = 0,
    SyntheticDiagnostic = 1,
    ExternalDecoded = 2, // Reserved for future Android H.264 decoded frames
};

enum class FrameAvailability : uint32_t {
    Unavailable = 0,
    Standby = 1,
    Active = 2,
    Stale = 3,
};

struct VideoFormat {
    uint32_t width = 0;
    uint32_t height = 0;
    uint32_t fpsNumerator = 30;
    uint32_t fpsDenominator = 1;
    PixelFormat format = PixelFormat::NV12;

    constexpr bool IsValid() const noexcept {
        return width > 0 && height > 0 &&
               (width % 2 == 0) && (height % 2 == 0) &&
               fpsNumerator > 0 && fpsDenominator > 0 &&
               format == PixelFormat::NV12;
    }

    constexpr uint32_t StrideBytes() const noexcept {
        return width;
    }

    constexpr size_t FrameSizeBytes() const noexcept {
        if (!IsValid()) return 0;
        // NV12: Y plane (stride * height) + UV plane (stride * height / 2)
        return static_cast<size_t>(width) * static_cast<size_t>(height) * 3 / 2;
    }

    constexpr int64_t FrameDurationHns() const noexcept {
        if (fpsNumerator == 0) return 0;
        return (10'000'000LL * static_cast<int64_t>(fpsDenominator)) / static_cast<int64_t>(fpsNumerator);
    }

    constexpr bool operator==(const VideoFormat& other) const noexcept {
        return width == other.width &&
               height == other.height &&
               fpsNumerator == other.fpsNumerator &&
               fpsDenominator == other.fpsDenominator &&
               format == other.format;
    }
};

// Initial supported configurations (explicitly excludes 4K, 60 FPS, and HDR).
inline constexpr std::array<VideoFormat, 3> kSupportedFormats = {{
    {640, 480, 30, 1, PixelFormat::NV12},
    {1280, 720, 30, 1, PixelFormat::NV12},
    {1920, 1080, 30, 1, PixelFormat::NV12},
}};

inline constexpr uint32_t kMaxSupportedWidth = 1920;
inline constexpr uint32_t kMaxSupportedHeight = 1080;
inline constexpr size_t kMaxFramePayloadBytes =
    static_cast<size_t>(kMaxSupportedWidth) * static_cast<size_t>(kMaxSupportedHeight) * 3 / 2;

bool IsSupportedVideoFormat(const VideoFormat& fmt) noexcept;

// Scales or copies an NV12 frame into a destination NV12 buffer while preserving aspect ratio
// (centered letterbox/pillarbox with dark graphite bars when aspect ratios differ).
// Respects both source and destination row strides for Y and UV planes.
bool ScaleAndCopyNv12PreserveAspect(
    const uint8_t* src,
    size_t srcSizeBytes,
    uint32_t srcWidth,
    uint32_t srcHeight,
    uint32_t srcStrideBytes,
    uint8_t* dst,
    size_t dstCapacityBytes,
    uint32_t dstWidth,
    uint32_t dstHeight,
    uint32_t dstStrideBytes) noexcept;

struct FrameMetadata {
    uint32_t width = 0;
    uint32_t height = 0;
    uint32_t strideBytes = 0;
    PixelFormat format = PixelFormat::NV12;
    FrameSourceKind sourceKind = FrameSourceKind::Standby;
    FrameAvailability availability = FrameAvailability::Standby;
    uint64_t sequence = 0;
    int64_t timestampHns = 0; // 100-nanosecond monotonic timestamp
    int64_t durationHns = 333'333;
};

class IFrameProvider {
public:
    virtual ~IFrameProvider() = default;

    // Writes the next frame into dst (capacity dstCapacityBytes).
    // Returns true on success and populates outMeta.
    virtual bool FillFrame(
        const VideoFormat& requestedFormat,
        uint8_t* dst,
        size_t dstCapacityBytes,
        uint32_t dstStrideBytes,
        int64_t timestampHns,
        FrameMetadata& outMeta) = 0;

    virtual FrameSourceKind Kind() const noexcept = 0;
    virtual void Reset() noexcept = 0;
};

// Bounded single-slot latest-frame buffer (no unbounded queues).
// Suitable for decoupling future decoded Android video frames from Frame Server pulls.
class LatestFrameSlot {
public:
    LatestFrameSlot() = default;

    bool Publish(const FrameMetadata& meta, const uint8_t* data, size_t dataSizeBytes);
    bool TryCopyLatest(
        uint8_t* dst,
        size_t dstCapacityBytes,
        int64_t nowHns,
        int64_t maxAgeHns,
        FrameMetadata& outMeta) const;
    void Clear() noexcept;

    uint64_t CurrentSequence() const noexcept;

private:
    mutable std::mutex mutex_;
    FrameMetadata meta_{};
    std::vector<uint8_t> buffer_;
    bool hasFrame_ = false;
};

// Neutral standby frame generator ("Nexus Camera — Waiting for phone connection").
class StandbyFrameProvider final : public IFrameProvider {
public:
    bool FillFrame(
        const VideoFormat& requestedFormat,
        uint8_t* dst,
        size_t dstCapacityBytes,
        uint32_t dstStrideBytes,
        int64_t timestampHns,
        FrameMetadata& outMeta) override;

    FrameSourceKind Kind() const noexcept override { return FrameSourceKind::Standby; }
    void Reset() noexcept override;

private:
    uint64_t sequence_ = 0;
    uint32_t cachedWidth_ = 0;
    uint32_t cachedHeight_ = 0;
    std::vector<uint8_t> cachedNv12_;
};

// On-demand animated diagnostic test pattern (color bars, moving indicator, counter, resolution, timestamp).
class SyntheticFrameProvider final : public IFrameProvider {
public:
    bool FillFrame(
        const VideoFormat& requestedFormat,
        uint8_t* dst,
        size_t dstCapacityBytes,
        uint32_t dstStrideBytes,
        int64_t timestampHns,
        FrameMetadata& outMeta) override;

    FrameSourceKind Kind() const noexcept override { return FrameSourceKind::SyntheticDiagnostic; }
    void Reset() noexcept override;

    uint64_t FrameCount() const noexcept { return sequence_; }

private:
    uint64_t sequence_ = 0;
    uint32_t cachedWidth_ = 0;
    uint32_t cachedHeight_ = 0;
    std::vector<uint8_t> cachedNv12_;
};

class SharedMemoryFrameReader;

// Routes sample pulls to live external frames first, then diagnostic mode, or standby fallback.
class FrameSourceRouter {
public:
    FrameSourceRouter();

    void SetDiagnosticMode(bool enabled) noexcept;
    bool IsDiagnosticMode() const noexcept;

    // External decoded frame ingestion point (used by future Android video pipeline).
    LatestFrameSlot& ExternalSlot() noexcept { return externalSlot_; }

    // Optional cross-process shared-memory reader polled before diagnostic/standby fallback.
    void SetSharedMemoryReader(SharedMemoryFrameReader* reader) noexcept;

    bool ProduceNextFrame(
        const VideoFormat& requestedFormat,
        uint8_t* dst,
        size_t dstCapacityBytes,
        uint32_t dstStrideBytes,
        int64_t timestampHns,
        FrameMetadata& outMeta);

    void Reset() noexcept;

private:
    mutable std::mutex mutex_;
    bool diagnosticMode_ = false;
    int64_t lastTimestampHns_ = -1;
    int64_t externalMaxAgeHns_ = 10'000'000LL; // 1.0 second freshness & grace period
    StandbyFrameProvider standby_;
    SyntheticFrameProvider synthetic_;
    LatestFrameSlot externalSlot_;
    SharedMemoryFrameReader* sharedReader_ = nullptr;
    std::vector<uint8_t> sharedScratch_;
    // Bounded single-frame retention during transient contention/jitter (cleared immediately on ProducerStopped).
    std::vector<uint8_t> lastValidFrame_;
    FrameMetadata lastValidMeta_{};
    uint32_t lastValidGeneration_ = 0;
    int64_t lastValidSeenHns_ = -1;
    bool hasLastValidFrame_ = false;
    uint64_t transientHoldCount_ = 0;
    uint64_t standbyTransitionCount_ = 0;
};

} // namespace nexus::vcam
