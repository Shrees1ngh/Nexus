#include <cstdint>
#include <cstring>
#include <iostream>
#include <vector>

#include "nexus_vcam/FrameProvider.h"
#include "nexus_vcam/SharedMemoryFrameProtocol.h"

using namespace nexus::vcam;

namespace {

int g_passed = 0;
int g_failed = 0;

void Check(bool condition, const char* name) {
    if (condition) {
        std::cout << "PASS: " << name << "\n";
        ++g_passed;
    } else {
        std::cerr << "FAIL: " << name << "\n";
        ++g_failed;
    }
}

void TestSupportedFormatsAndRejection() {
    Check(IsSupportedVideoFormat({640, 480, 30, 1, PixelFormat::NV12}), "640x480@30 NV12 supported");
    Check(IsSupportedVideoFormat({1280, 720, 30, 1, PixelFormat::NV12}), "1280x720@30 NV12 supported");
    Check(IsSupportedVideoFormat({1920, 1080, 30, 1, PixelFormat::NV12}), "1920x1080@30 NV12 supported");

    Check(!IsSupportedVideoFormat({3840, 2160, 30, 1, PixelFormat::NV12}), "4K rejected");
    Check(!IsSupportedVideoFormat({1280, 720, 60, 1, PixelFormat::NV12}), "60 FPS rejected");
    Check(!IsSupportedVideoFormat({641, 480, 30, 1, PixelFormat::NV12}), "Odd width rejected");
    Check(!IsSupportedVideoFormat({1280, 720, 30, 1, PixelFormat::Unknown}), "Unknown format rejected");
}

void TestFrameSizeAndStrideMath() {
    const VideoFormat vga{640, 480, 30, 1, PixelFormat::NV12};
    const VideoFormat hd{1280, 720, 30, 1, PixelFormat::NV12};
    const VideoFormat fhd{1920, 1080, 30, 1, PixelFormat::NV12};

    Check(vga.FrameSizeBytes() == 640u * 480u * 3u / 2u, "VGA NV12 frame size exact");
    Check(hd.FrameSizeBytes() == 1280u * 720u * 3u / 2u, "720p NV12 frame size exact");
    Check(fhd.FrameSizeBytes() == 1920u * 1080u * 3u / 2u, "1080p NV12 frame size exact");
    Check(fhd.FrameSizeBytes() == kMaxFramePayloadBytes, "Max payload equals 1080p NV12");
    Check(hd.FrameDurationHns() == 333'333LL, "30 FPS duration in 100-ns units");
}

void TestStandbyAndSyntheticGeneration() {
    const VideoFormat fmt{640, 480, 30, 1, PixelFormat::NV12};
    std::vector<uint8_t> buf1(fmt.FrameSizeBytes(), 0);
    std::vector<uint8_t> buf2(fmt.FrameSizeBytes(), 0);
    FrameMetadata meta1{}, meta2{};

    StandbyFrameProvider standby;
    bool okStandby = standby.FillFrame(fmt, buf1.data(), buf1.size(), fmt.StrideBytes(), 100'000LL, meta1);
    Check(okStandby && meta1.sourceKind == FrameSourceKind::Standby && meta1.availability == FrameAvailability::Standby,
          "Standby frame fills valid buffer");
    Check(meta1.sequence == 1, "Standby sequence increments");

    // Reject undersized buffer and insufficient stride.
    Check(!standby.FillFrame(fmt, buf1.data(), 100, fmt.StrideBytes(), 200'000LL, meta1),
          "Undersized buffer rejected");
    Check(!standby.FillFrame(fmt, buf1.data(), buf1.size(), fmt.StrideBytes() - 2, 200'000LL, meta1),
          "Too-small stride rejected");

    SyntheticFrameProvider synth;
    bool s1 = synth.FillFrame(fmt, buf1.data(), buf1.size(), fmt.StrideBytes(), 100'000LL, meta1);
    bool s2 = synth.FillFrame(fmt, buf2.data(), buf2.size(), fmt.StrideBytes(), 433'333LL, meta2);
    Check(s1 && s2 && meta1.sequence == 1 && meta2.sequence == 2,
          "Synthetic frame sequence increments");
    Check(std::memcmp(buf1.data(), buf2.data(), buf1.size()) != 0,
          "Synthetic consecutive frames differ (animated indicator/counter)");

    synth.Reset();
    Check(synth.FrameCount() == 0, "Synthetic reset clears counter");
}

void TestRouterModeAndMonotonicTimestamps() {
    const VideoFormat fmt{1280, 720, 30, 1, PixelFormat::NV12};
    std::vector<uint8_t> buf(fmt.FrameSizeBytes(), 0);
    FrameSourceRouter router;
    FrameMetadata meta1{}, meta2{}, meta3{};

    Check(!router.IsDiagnosticMode(), "Diagnostic mode defaults to off (standby)");
    router.ProduceNextFrame(fmt, buf.data(), buf.size(), fmt.StrideBytes(), 1'000'000LL, meta1);
    Check(meta1.sourceKind == FrameSourceKind::Standby, "Default output is standby");

    // Non-monotonic timestamp passed in must still produce strictly increasing output timestamp.
    router.ProduceNextFrame(fmt, buf.data(), buf.size(), fmt.StrideBytes(), 500'000LL, meta2);
    Check(meta2.timestampHns > meta1.timestampHns, "Non-monotonic input clamped to monotonic timestamp");

    router.SetDiagnosticMode(true);
    router.ProduceNextFrame(fmt, buf.data(), buf.size(), fmt.StrideBytes(), 2'000'000LL, meta3);
    Check(meta3.sourceKind == FrameSourceKind::SyntheticDiagnostic && meta3.timestampHns > meta2.timestampHns,
          "Diagnostic mode switches cleanly and stays monotonic");

    router.SetDiagnosticMode(false);
    router.ProduceNextFrame(fmt, buf.data(), buf.size(), fmt.StrideBytes(), 3'000'000LL, meta3);
    Check(meta3.sourceKind == FrameSourceKind::Standby, "Disabling diagnostic returns to standby");
}

void TestLatestFrameSlotAndStaleFallback() {
    const VideoFormat fmt{640, 480, 30, 1, PixelFormat::NV12};
    std::vector<uint8_t> extFrame(fmt.FrameSizeBytes(), 0x5A);
    std::vector<uint8_t> out(fmt.FrameSizeBytes(), 0);

    FrameMetadata pubMeta{};
    pubMeta.width = fmt.width;
    pubMeta.height = fmt.height;
    pubMeta.strideBytes = fmt.StrideBytes();
    pubMeta.format = PixelFormat::NV12;
    pubMeta.sourceKind = FrameSourceKind::ExternalDecoded;
    pubMeta.sequence = 42;
    pubMeta.timestampHns = 5'000'000LL;

    FrameSourceRouter router;
    Check(router.ExternalSlot().Publish(pubMeta, extFrame.data(), extFrame.size()),
          "External frame slot accepts valid frame");

    // Fresh frame should be delivered.
    FrameMetadata got{};
    router.ProduceNextFrame(fmt, out.data(), out.size(), fmt.StrideBytes(), 5'200'000LL, got);
    Check(got.sourceKind == FrameSourceKind::ExternalDecoded && out[0] == 0x5A,
          "Router delivers fresh external decoded frame");

    // Stale frame (> 1s old) should automatically fall back to standby.
    router.ProduceNextFrame(fmt, out.data(), out.size(), fmt.StrideBytes(), 20'000'000LL, got);
    Check(got.sourceKind == FrameSourceKind::Standby,
          "Router falls back to standby on stale external frame");

    // Oversized external payload must be rejected.
    std::vector<uint8_t> tooBig(kMaxFramePayloadBytes + 16, 0);
    Check(!router.ExternalSlot().Publish(pubMeta, tooBig.data(), tooBig.size()),
          "External slot rejects oversized payload");
}

void TestSharedMemoryHeaderValidation() {
    SharedFrameHeader hdr{};
    hdr.width = 1280;
    hdr.height = 720;
    hdr.strideBytes = 1280;
    hdr.pixelFormat = static_cast<uint32_t>(PixelFormat::NV12);
    hdr.payloadBytes = 1280u * 720u * 3u / 2u;
    hdr.producerState = 1;
    hdr.sequence = 10; // Even = consistent
    hdr.timestampHns = 1'000'000LL;

    Check(ValidateSharedFrameHeader(hdr, 1'100'000LL), "Valid shared frame header accepted");

    auto oddSeq = hdr;
    oddSeq.sequence = 11;
    Check(!ValidateSharedFrameHeader(oddSeq, 1'100'000LL), "Odd seqlock (torn write) rejected");

    auto badMagic = hdr;
    badMagic.magic = 0x12345678u;
    Check(!ValidateSharedFrameHeader(badMagic, 1'100'000LL), "Invalid magic rejected");

    auto stale = hdr;
    Check(!ValidateSharedFrameHeader(stale, 20'000'000LL), "Stale timestamp rejected");

    auto huge = hdr;
    huge.payloadBytes = static_cast<uint32_t>(kMaxFramePayloadBytes + 1);
    Check(!ValidateSharedFrameHeader(huge, 1'100'000LL), "Oversized payload rejected");

    auto stopped = hdr;
    stopped.producerState = 0;
    Check(!ValidateSharedFrameHeader(stopped, 1'100'000LL), "Stopped producer rejected");
}

} // namespace

int main() {
    TestSupportedFormatsAndRejection();
    TestFrameSizeAndStrideMath();
    TestStandbyAndSyntheticGeneration();
    TestRouterModeAndMonotonicTimestamps();
    TestLatestFrameSlotAndStaleFallback();
    TestSharedMemoryHeaderValidation();

    std::cout << "\nNative virtual camera core tests: " << g_passed << " passed, " << g_failed << " failed.\n";
    return g_failed == 0 ? 0 : 1;
}
