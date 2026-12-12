#pragma once

#include <cstddef>
#include <cstdint>

#include "nexus_vcam/FrameProvider.h"

namespace nexus::vcam {

// Contract for cross-process shared-memory frame delivery between the future
// Nexus desktop video decoder and the Windows Camera Frame Server media source.
//
// Security design (enforced when IPC mapping is opened in the streaming milestone):
// - Restrictive SDDL ACL granting write access only to the owning user SID and
//   read-only access to the Frame Server service identity (LOCAL SERVICE) / SYSTEM.
// - Never use Everyone/Users write access or unbounded global mappings.
// - Fixed-size bounded payload matching kMaxFramePayloadBytes (1920x1080 NV12).
// - Odd/even seqlock-style sequence counter prevents torn frames without blocking
//   the Frame Server thread.
inline constexpr uint32_t kSharedFrameMagic = 0x4E585643u; // "NXVC"
inline constexpr uint32_t kSharedFrameVersion = 1u;
inline constexpr int64_t kDefaultStaleFrameTimeoutHns = 10'000'000LL; // 1.0 s

struct alignas(8) SharedFrameHeader {
    uint32_t magic = kSharedFrameMagic;
    uint32_t version = kSharedFrameVersion;
    uint32_t width = 0;
    uint32_t height = 0;
    uint32_t strideBytes = 0;
    uint32_t pixelFormat = static_cast<uint32_t>(PixelFormat::NV12);
    uint32_t payloadBytes = 0;
    uint32_t producerState = 0; // 0 = stopped, 1 = active
    uint64_t sequence = 0;      // Even = consistent frame, Odd = write in progress
    int64_t timestampHns = 0;   // Monotonic 100-ns timestamp
    uint32_t reserved0 = 0;
    uint32_t reserved1 = 0;
};

inline constexpr size_t kSharedFrameMappingTotalBytes =
    sizeof(SharedFrameHeader) + kMaxFramePayloadBytes;

// Validates a header read from shared memory before touching payload bytes.
inline bool ValidateSharedFrameHeader(
    const SharedFrameHeader& header,
    int64_t nowHns,
    int64_t maxAgeHns = kDefaultStaleFrameTimeoutHns) noexcept {
    if (header.magic != kSharedFrameMagic) return false;
    if (header.version != kSharedFrameVersion) return false;
    if (header.producerState != 1u) return false;
    if ((header.sequence & 1ULL) != 0ULL) return false; // Write in progress (torn frame)
    if (header.pixelFormat != static_cast<uint32_t>(PixelFormat::NV12)) return false;

    VideoFormat fmt{};
    fmt.width = header.width;
    fmt.height = header.height;
    fmt.fpsNumerator = 30;
    fmt.fpsDenominator = 1;
    fmt.format = PixelFormat::NV12;
    if (!IsSupportedVideoFormat(fmt)) return false;

    if (header.strideBytes < header.width) return false;
    const size_t minPayload = static_cast<size_t>(header.strideBytes) * header.height * 3 / 2;
    if (header.payloadBytes < minPayload || header.payloadBytes > kMaxFramePayloadBytes) {
        return false;
    }

    if (maxAgeHns > 0 && nowHns >= header.timestampHns) {
        if ((nowHns - header.timestampHns) > maxAgeHns) {
            return false; // Stale frame
        }
    }

    return true;
}

} // namespace nexus::vcam
