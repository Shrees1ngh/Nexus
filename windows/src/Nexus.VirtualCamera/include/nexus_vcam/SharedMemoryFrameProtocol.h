#pragma once

#include <cstddef>
#include <cstdint>

#include "nexus_vcam/FrameProvider.h"

namespace nexus::vcam {

// Contract for cross-process shared-memory frame delivery between the
// Nexus desktop video decoder and the Windows Camera Frame Server media source.
//
// Security & privacy notes (temporary file-backed IPC):
// - Non-elevated desktop apps in Session 1 lack SeCreateGlobalPrivilege required to
//   create Global\ pagefile-backed mappings visible to Frame Server (Session 0, LOCAL SERVICE).
// - `%ProgramData%\ProjectNexus\vcam-frame.bin` is therefore retained with strict ACLs:
//   owning user SID (FullControl), SYSTEM (FullControl), Administrators (FullControl),
//   and LOCAL SERVICE (Read only). Inherited Users/Everyone access is removed.
// - Reparse points / symlinks are rejected before mapping (FILE_FLAG_OPEN_REPARSE_POINT).
// - On stop/clear/dispose, the desktop publisher sets producerState = 0, payloadBytes = 0,
//   and zeroes the mapped payload bytes. NOTE: zeroing a file-backed view does NOT
//   guarantee secure erasure of previously flushed physical disk/SSD blocks.
// - Per-frame disk flushing is NOT performed; frames live in the OS unified page cache.
// - Odd/even seqlock-style sequence counter prevents torn frames without blocking
//   the Frame Server thread indefinitely (bounded retries).
inline constexpr uint32_t kSharedFrameMagic = 0x4E585643u; // "NXVC"
inline constexpr uint32_t kSharedFrameVersion = 1u;
inline constexpr int64_t kDefaultStaleFrameTimeoutHns = 10'000'000LL; // 1.0 s
inline constexpr int kMaxSeqlockReadRetries = 8;

enum class SharedFrameReadStatus : uint32_t {
    ProducerStopped = 0,     // Explicit stop / missing mapping / invalid header -> immediate standby
    FrameOk = 1,             // Valid consistent frame read
    TransientContention = 2, // Seqlock write in progress across retries -> hold last valid frame briefly
    Stale = 3                // Producer still marked active, timestamp expired
};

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
    int64_t timestampHns = 0;   // Monotonic 100-ns timestamp (MFGetSystemTime)
    uint32_t streamGeneration = 0; // Monotonic stream generation (low 32 bits)
    uint32_t rotationDegrees = 0;  // 0, 90, 180, or 270
};

static_assert(sizeof(SharedFrameHeader) == 56, "SharedFrameHeader must be exactly 56 bytes to match WebcamFramePublisher.cs");
static_assert(offsetof(SharedFrameHeader, magic) == 0, "magic offset mismatch");
static_assert(offsetof(SharedFrameHeader, version) == 4, "version offset mismatch");
static_assert(offsetof(SharedFrameHeader, width) == 8, "width offset mismatch");
static_assert(offsetof(SharedFrameHeader, height) == 12, "height offset mismatch");
static_assert(offsetof(SharedFrameHeader, strideBytes) == 16, "strideBytes offset mismatch");
static_assert(offsetof(SharedFrameHeader, pixelFormat) == 20, "pixelFormat offset mismatch");
static_assert(offsetof(SharedFrameHeader, payloadBytes) == 24, "payloadBytes offset mismatch");
static_assert(offsetof(SharedFrameHeader, producerState) == 28, "producerState offset mismatch");
static_assert(offsetof(SharedFrameHeader, sequence) == 32, "sequence offset mismatch");
static_assert(offsetof(SharedFrameHeader, timestampHns) == 40, "timestampHns offset mismatch");
static_assert(offsetof(SharedFrameHeader, streamGeneration) == 48, "streamGeneration offset mismatch");
static_assert(offsetof(SharedFrameHeader, rotationDegrees) == 52, "rotationDegrees offset mismatch");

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

    // Allow both landscape (up to 1920x1080) and rotated portrait (up to 1080x1920) NV12 frames.
    const uint32_t longEdge = header.width > header.height ? header.width : header.height;
    const uint32_t shortEdge = header.width < header.height ? header.width : header.height;
    if (header.width == 0 || header.height == 0 ||
        (header.width % 2 != 0) || (header.height % 2 != 0) ||
        longEdge > kMaxSupportedWidth || shortEdge > kMaxSupportedHeight) {
        return false;
    }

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

// Reads the latest consistent NV12 frame from the restricted file-backed shared mapping
// with bounded seqlock retries. Never blocks Frame Server indefinitely.
class SharedMemoryFrameReader {
public:
    SharedMemoryFrameReader();
    explicit SharedMemoryFrameReader(std::wstring backingFilePath);
    ~SharedMemoryFrameReader();

    SharedMemoryFrameReader(const SharedMemoryFrameReader&) = delete;
    SharedMemoryFrameReader& operator=(const SharedMemoryFrameReader&) = delete;

    // Attempts to copy and validate the latest frame into outBuffer.
    // Distinguishes explicit stop from transient seqlock contention so FrameSourceRouter
    // never flashes standby on a single contended read.
    SharedFrameReadStatus TryReadLatestEx(
        std::vector<uint8_t>& outBuffer,
        int64_t nowHns,
        int64_t maxAgeHns,
        FrameMetadata& outMeta,
        uint32_t& outStreamGeneration,
        uint32_t& outRotationDegrees) noexcept;

    bool TryReadLatest(
        std::vector<uint8_t>& outBuffer,
        int64_t nowHns,
        int64_t maxAgeHns,
        FrameMetadata& outMeta,
        uint32_t& outStreamGeneration,
        uint32_t& outRotationDegrees) noexcept {
        return TryReadLatestEx(outBuffer, nowHns, maxAgeHns, outMeta, outStreamGeneration, outRotationDegrees)
            == SharedFrameReadStatus::FrameOk;
    }

    void Close() noexcept;

private:
    bool EnsureMappedLocked(int64_t nowHns) noexcept;

    std::mutex mutex_;
    std::wstring backingFilePath_;
    void* fileHandle_ = nullptr;    // HANDLE (avoid leaking windows.h into header)
    void* mappingHandle_ = nullptr; // HANDLE
    const uint8_t* viewPtr_ = nullptr;
    int64_t lastOpenAttemptHns_ = -1;
};

} // namespace nexus::vcam
