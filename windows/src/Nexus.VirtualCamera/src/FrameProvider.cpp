#include "nexus_vcam/FrameProvider.h"
#include "nexus_vcam/SharedMemoryFrameProtocol.h"

#include <algorithm>
#include <array>
#include <atomic>
#include <cstdio>
#include <cstring>

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <shlobj.h>
#endif

namespace nexus::vcam {
namespace {

struct YuvColor {
    uint8_t y;
    uint8_t u;
    uint8_t v;
};

// Rec. 601 studio-range approximations for crisp color bars and Nexus Graphite & Citron accents.
constexpr YuvColor kColorGraphiteBg = {30, 128, 128};   // #141617-like dark slate
constexpr YuvColor kColorCardBg     = {45, 128, 127};   // #292E30-like card
constexpr YuvColor kColorCitron     = {206, 102, 134};  // #DCE39F-like Nexus accent
constexpr YuvColor kColorTextLight  = {235, 128, 128};  // Crisp light text
constexpr YuvColor kColorTextMuted  = {172, 129, 127};  // Secondary text

// 7-bar diagnostic palette (white, yellow, cyan, green, magenta, red, blue).
constexpr std::array<YuvColor, 7> kColorBars = {{
    {210, 128, 128}, // White
    {185, 44, 142},  // Yellow
    {155, 160, 44},  // Cyan
    {135, 76, 54},   // Green
    {105, 180, 202}, // Magenta
    {81, 90, 218},   // Red
    {41, 215, 118},  // Blue
}};

void FillRectNv12(
    uint8_t* dst,
    uint32_t frameWidth,
    uint32_t frameHeight,
    uint32_t stride,
    uint32_t x,
    uint32_t y,
    uint32_t w,
    uint32_t h,
    YuvColor color) noexcept {
    if (x >= frameWidth || y >= frameHeight) return;
    const uint32_t xEnd = std::min(x + w, frameWidth);
    const uint32_t yEnd = std::min(y + h, frameHeight);

    for (uint32_t row = y; row < yEnd; ++row) {
        uint8_t* yRow = dst + static_cast<size_t>(row) * stride;
        std::memset(yRow + x, color.y, xEnd - x);
    }

    uint8_t* uvBase = dst + static_cast<size_t>(stride) * frameHeight;
    const uint32_t uvRowStart = y / 2;
    const uint32_t uvRowEnd = std::min((yEnd + 1) / 2, frameHeight / 2);
    const uint32_t uvColStart = (x / 2) * 2;
    const uint32_t uvColEnd = std::min(((xEnd + 1) / 2) * 2, frameWidth);

    for (uint32_t uvRow = uvRowStart; uvRow < uvRowEnd; ++uvRow) {
        uint8_t* rowPtr = uvBase + static_cast<size_t>(uvRow) * stride;
        for (uint32_t col = uvColStart; col + 1 < uvColEnd; col += 2) {
            rowPtr[col] = color.u;
            rowPtr[col + 1] = color.v;
        }
    }
}

// Minimal 5x7 uppercase/digit/symbol glyph bitmask (each row is 5 bits, MSB on the left).
struct Glyph {
    char ch;
    std::array<uint8_t, 7> rows;
};

constexpr std::array<Glyph, 44> kGlyphs = {{
    {'A', {0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11}},
    {'B', {0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E}},
    {'C', {0x0E, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0E}},
    {'D', {0x1C, 0x12, 0x11, 0x11, 0x11, 0x12, 0x1C}},
    {'E', {0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F}},
    {'F', {0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10}},
    {'G', {0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0F}},
    {'H', {0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11}},
    {'I', {0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E}},
    {'J', {0x07, 0x02, 0x02, 0x02, 0x12, 0x12, 0x0C}},
    {'K', {0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11}},
    {'L', {0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F}},
    {'M', {0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11}},
    {'N', {0x11, 0x19, 0x15, 0x13, 0x11, 0x11, 0x11}},
    {'O', {0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E}},
    {'P', {0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10}},
    {'Q', {0x0E, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0D}},
    {'R', {0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11}},
    {'S', {0x0F, 0x10, 0x10, 0x0E, 0x01, 0x01, 0x1E}},
    {'T', {0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04}},
    {'U', {0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E}},
    {'V', {0x11, 0x11, 0x11, 0x11, 0x11, 0x0A, 0x04}},
    {'W', {0x11, 0x11, 0x11, 0x15, 0x15, 0x1B, 0x11}},
    {'X', {0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11}},
    {'Y', {0x11, 0x11, 0x0A, 0x04, 0x04, 0x04, 0x04}},
    {'Z', {0x1F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1F}},
    {'0', {0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E}},
    {'1', {0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E}},
    {'2', {0x0E, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1F}},
    {'3', {0x1E, 0x01, 0x01, 0x0E, 0x01, 0x01, 0x1E}},
    {'4', {0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02}},
    {'5', {0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E}},
    {'6', {0x0E, 0x10, 0x1E, 0x11, 0x11, 0x11, 0x0E}},
    {'7', {0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08}},
    {'8', {0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E}},
    {'9', {0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x1C}},
    {':', {0x00, 0x04, 0x04, 0x00, 0x04, 0x04, 0x00}},
    {'.', {0x00, 0x00, 0x00, 0x00, 0x00, 0x0C, 0x0C}},
    {'-', {0x00, 0x00, 0x00, 0x1F, 0x00, 0x00, 0x00}},
    {'/', {0x01, 0x02, 0x02, 0x04, 0x08, 0x08, 0x10}},
    {'=', {0x00, 0x00, 0x1F, 0x00, 0x1F, 0x00, 0x00}},
    {'#', {0x0A, 0x0A, 0x1F, 0x0A, 0x1F, 0x0A, 0x0A}},
    {'(', {0x02, 0x04, 0x08, 0x08, 0x08, 0x04, 0x02}},
    {')', {0x08, 0x04, 0x02, 0x02, 0x02, 0x04, 0x08}},
}};

const Glyph* FindGlyph(char c) noexcept {
    if (c >= 'a' && c <= 'z') {
        c = static_cast<char>(c - ('a' - 'A'));
    }
    for (const auto& g : kGlyphs) {
        if (g.ch == c) return &g;
    }
    return nullptr;
}

void DrawTextNv12(
    uint8_t* dst,
    uint32_t frameWidth,
    uint32_t frameHeight,
    uint32_t stride,
    uint32_t startX,
    uint32_t startY,
    uint32_t scale,
    const char* text,
    YuvColor color) noexcept {
    uint32_t cursorX = startX;
    for (const char* p = text; *p != '\0'; ++p) {
        if (*p == ' ') {
            cursorX += 6 * scale;
            continue;
        }
        const Glyph* glyph = FindGlyph(*p);
        if (glyph) {
            for (uint32_t r = 0; r < 7; ++r) {
                const uint8_t bits = glyph->rows[r];
                for (uint32_t c = 0; c < 5; ++c) {
                    if (bits & (1u << (4u - c))) {
                        FillRectNv12(
                            dst,
                            frameWidth,
                            frameHeight,
                            stride,
                            cursorX + c * scale,
                            startY + r * scale,
                            scale,
                            scale,
                            color);
                    }
                }
            }
        }
        cursorX += 6 * scale;
    }
}

void DrawCenteredTextNv12(
    uint8_t* dst,
    uint32_t frameWidth,
    uint32_t frameHeight,
    uint32_t stride,
    uint32_t centerY,
    uint32_t scale,
    const char* text,
    YuvColor color) noexcept {
    const size_t len = std::strlen(text);
    const uint32_t textWidth = static_cast<uint32_t>(len) * 6u * scale;
    const uint32_t startX = textWidth < frameWidth ? (frameWidth - textWidth) / 2 : 0;
    const uint32_t startY = centerY >= (7u * scale / 2u) ? centerY - (7u * scale / 2u) : 0;
    DrawTextNv12(dst, frameWidth, frameHeight, stride, startX, startY, scale, text, color);
}

bool ValidateDestinationBuffer(
    const VideoFormat& fmt,
    uint8_t* dst,
    size_t dstCapacityBytes,
    uint32_t dstStrideBytes) noexcept {
    if (!dst || !IsSupportedVideoFormat(fmt)) return false;
    if (dstStrideBytes < fmt.width) return false;
    const size_t requiredBytes = static_cast<size_t>(dstStrideBytes) * fmt.height * 3 / 2;
    return dstCapacityBytes >= requiredBytes;
}

} // namespace

bool IsSupportedVideoFormat(const VideoFormat& fmt) noexcept {
    for (const auto& candidate : kSupportedFormats) {
        if (candidate == fmt) return true;
    }
    return false;
}

bool LatestFrameSlot::Publish(const FrameMetadata& meta, const uint8_t* data, size_t dataSizeBytes) {
    if (!data || dataSizeBytes == 0 || dataSizeBytes > kMaxFramePayloadBytes) {
        return false;
    }
    VideoFormat fmt{};
    fmt.width = meta.width;
    fmt.height = meta.height;
    fmt.fpsNumerator = 30;
    fmt.fpsDenominator = 1;
    fmt.format = meta.format;
    if (!IsSupportedVideoFormat(fmt)) {
        return false;
    }
    if (meta.strideBytes < meta.width) {
        return false;
    }
    const size_t minBytes = static_cast<size_t>(meta.strideBytes) * meta.height * 3 / 2;
    if (dataSizeBytes < minBytes) {
        return false;
    }

    std::lock_guard<std::mutex> lock(mutex_);
    buffer_.assign(data, data + dataSizeBytes);
    meta_ = meta;
    hasFrame_ = true;
    return true;
}

bool LatestFrameSlot::TryCopyLatest(
    uint8_t* dst,
    size_t dstCapacityBytes,
    int64_t nowHns,
    int64_t maxAgeHns,
    FrameMetadata& outMeta) const {
    if (!dst) return false;
    std::lock_guard<std::mutex> lock(mutex_);
    if (!hasFrame_ || buffer_.empty()) return false;
    if (dstCapacityBytes < buffer_.size()) return false;
    if (maxAgeHns > 0 && nowHns >= meta_.timestampHns && (nowHns - meta_.timestampHns) > maxAgeHns) {
        outMeta = meta_;
        outMeta.availability = FrameAvailability::Stale;
        return false;
    }

    std::memcpy(dst, buffer_.data(), buffer_.size());
    outMeta = meta_;
    outMeta.availability = FrameAvailability::Active;
    return true;
}

void LatestFrameSlot::Clear() noexcept {
    std::lock_guard<std::mutex> lock(mutex_);
    buffer_.clear();
    meta_ = {};
    hasFrame_ = false;
}

uint64_t LatestFrameSlot::CurrentSequence() const noexcept {
    std::lock_guard<std::mutex> lock(mutex_);
    return meta_.sequence;
}

bool StandbyFrameProvider::FillFrame(
    const VideoFormat& requestedFormat,
    uint8_t* dst,
    size_t dstCapacityBytes,
    uint32_t dstStrideBytes,
    int64_t timestampHns,
    FrameMetadata& outMeta) {
    if (!ValidateDestinationBuffer(requestedFormat, dst, dstCapacityBytes, dstStrideBytes)) {
        return false;
    }

    const uint32_t w = requestedFormat.width;
    const uint32_t h = requestedFormat.height;
    const uint32_t scale = std::max(1u, w / 320u);

    FillRectNv12(dst, w, h, dstStrideBytes, 0, 0, w, h, kColorGraphiteBg);

    const uint32_t cardW = (w * 72u) / 100u;
    const uint32_t cardH = (h * 42u) / 100u;
    const uint32_t cardX = (w - cardW) / 2u;
    const uint32_t cardY = (h - cardH) / 2u;
    FillRectNv12(dst, w, h, dstStrideBytes, cardX, cardY, cardW, cardH, kColorCardBg);
    FillRectNv12(dst, w, h, dstStrideBytes, cardX, cardY, cardW, std::max(2u, scale * 2u), kColorCitron);

    DrawCenteredTextNv12(dst, w, h, dstStrideBytes, h / 2u - 12u * scale, scale + 1u, "NEXUS CAMERA", kColorCitron);
    DrawCenteredTextNv12(dst, w, h, dstStrideBytes, h / 2u + 8u * scale, std::max(1u, scale), "WAITING FOR PHONE CONNECTION", kColorTextLight);

    char resLine[64]{};
    std::snprintf(resLine, sizeof(resLine), "%uX%u  STANDBY", w, h);
    DrawCenteredTextNv12(dst, w, h, dstStrideBytes, cardY + cardH - 12u * scale, std::max(1u, scale), resLine, kColorTextMuted);

    ++sequence_;
    outMeta.width = w;
    outMeta.height = h;
    outMeta.strideBytes = dstStrideBytes;
    outMeta.format = requestedFormat.format;
    outMeta.sourceKind = FrameSourceKind::Standby;
    outMeta.availability = FrameAvailability::Standby;
    outMeta.sequence = sequence_;
    outMeta.timestampHns = timestampHns;
    outMeta.durationHns = requestedFormat.FrameDurationHns();
    return true;
}

void StandbyFrameProvider::Reset() noexcept {
    sequence_ = 0;
}

bool SyntheticFrameProvider::FillFrame(
    const VideoFormat& requestedFormat,
    uint8_t* dst,
    size_t dstCapacityBytes,
    uint32_t dstStrideBytes,
    int64_t timestampHns,
    FrameMetadata& outMeta) {
    if (!ValidateDestinationBuffer(requestedFormat, dst, dstCapacityBytes, dstStrideBytes)) {
        return false;
    }

    const uint32_t w = requestedFormat.width;
    const uint32_t h = requestedFormat.height;
    const uint32_t scale = std::max(1u, w / 320u);

    // Top 58%: color bars for verifying color space, stride, and aspect ratio.
    const uint32_t barsH = (h * 58u) / 100u;
    const uint32_t barCount = static_cast<uint32_t>(kColorBars.size());
    for (uint32_t i = 0; i < barCount; ++i) {
        const uint32_t x0 = (w * i) / barCount;
        const uint32_t x1 = (w * (i + 1u)) / barCount;
        FillRectNv12(dst, w, h, dstStrideBytes, x0, 0, x1 - x0, barsH, kColorBars[i]);
    }

    // Bottom 42%: Graphite diagnostic panel with moving indicator and live counters.
    FillRectNv12(dst, w, h, dstStrideBytes, 0, barsH, w, h - barsH, kColorGraphiteBg);
    FillRectNv12(dst, w, h, dstStrideBytes, 0, barsH, w, std::max(2u, scale), kColorCitron);

    // Moving Citron bar to detect frozen frames and verify frame pacing.
    const uint32_t trackY = barsH + std::max(8u, scale * 6u);
    const uint32_t trackH = std::max(8u, scale * 5u);
    const uint32_t markerW = std::max(16u, w / 16u);
    const uint32_t travel = w > markerW ? (w - markerW) : 0u;
    const uint32_t phase = static_cast<uint32_t>((sequence_ * 6u) % (travel > 0u ? travel * 2u : 1u));
    const uint32_t markerX = (phase < travel) ? phase : (travel * 2u - phase);
    FillRectNv12(dst, w, h, dstStrideBytes, 0, trackY, w, trackH, kColorCardBg);
    FillRectNv12(dst, w, h, dstStrideBytes, markerX, trackY, markerW, trackH, kColorCitron);

    const uint64_t seconds = static_cast<uint64_t>(timestampHns > 0 ? timestampHns / 10'000'000LL : 0LL);
    const uint64_t millis = static_cast<uint64_t>(timestampHns > 0 ? (timestampHns / 10'000LL) % 1000LL : 0LL);

    char headerLine[64]{};
    std::snprintf(headerLine, sizeof(headerLine), "NEXUS VIRTUAL CAMERA DIAGNOSTIC");
    DrawCenteredTextNv12(dst, w, h, dstStrideBytes, trackY + trackH + 14u * scale, std::max(1u, scale), headerLine, kColorCitron);

    char infoLine[96]{};
    std::snprintf(
        infoLine,
        sizeof(infoLine),
        "%uX%u 30FPS NV12  FRAME #%llu  T=%llu.%03lluS",
        w,
        h,
        static_cast<unsigned long long>(sequence_ + 1),
        static_cast<unsigned long long>(seconds),
        static_cast<unsigned long long>(millis));
    DrawCenteredTextNv12(dst, w, h, dstStrideBytes, trackY + trackH + 28u * scale, std::max(1u, scale), infoLine, kColorTextLight);

    ++sequence_;
    outMeta.width = w;
    outMeta.height = h;
    outMeta.strideBytes = dstStrideBytes;
    outMeta.format = requestedFormat.format;
    outMeta.sourceKind = FrameSourceKind::SyntheticDiagnostic;
    outMeta.availability = FrameAvailability::Active;
    outMeta.sequence = sequence_;
    outMeta.timestampHns = timestampHns;
    outMeta.durationHns = requestedFormat.FrameDurationHns();
    return true;
}

void SyntheticFrameProvider::Reset() noexcept {
    sequence_ = 0;
}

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
    uint32_t dstStrideBytes) noexcept {
    if (!src || !dst) return false;
    if (srcWidth == 0 || srcHeight == 0 || (srcWidth % 2) != 0 || (srcHeight % 2) != 0) return false;
    if (dstWidth == 0 || dstHeight == 0 || (dstWidth % 2) != 0 || (dstHeight % 2) != 0) return false;
    if (srcStrideBytes < srcWidth || dstStrideBytes < dstWidth) return false;

    const size_t srcRequired = static_cast<size_t>(srcStrideBytes) * srcHeight * 3 / 2;
    const size_t dstRequired = static_cast<size_t>(dstStrideBytes) * dstHeight * 3 / 2;
    if (srcSizeBytes < srcRequired || dstCapacityBytes < dstRequired) return false;

    const uint8_t* srcY = src;
    const uint8_t* srcUV = src + static_cast<size_t>(srcStrideBytes) * srcHeight;
    uint8_t* dstY = dst;
    uint8_t* dstUV = dst + static_cast<size_t>(dstStrideBytes) * dstHeight;

    // Fast path: exact dimensions match -> row-by-row copy respecting strides.
    if (srcWidth == dstWidth && srcHeight == dstHeight) {
        if (srcStrideBytes == dstStrideBytes) {
            std::memcpy(dst, src, dstRequired);
        } else {
            for (uint32_t y = 0; y < dstHeight; ++y) {
                std::memcpy(dstY + static_cast<size_t>(y) * dstStrideBytes,
                            srcY + static_cast<size_t>(y) * srcStrideBytes,
                            dstWidth);
            }
            const uint32_t uvHeight = dstHeight / 2;
            for (uint32_t uvRow = 0; uvRow < uvHeight; ++uvRow) {
                std::memcpy(dstUV + static_cast<size_t>(uvRow) * dstStrideBytes,
                            srcUV + static_cast<size_t>(uvRow) * srcStrideBytes,
                            dstWidth);
            }
        }
        return true;
    }

    // Compute aspect-preserving fit rectangle (even dimensions for NV12 chroma alignment).
    const uint64_t lhs = static_cast<uint64_t>(srcWidth) * dstHeight;
    const uint64_t rhs = static_cast<uint64_t>(dstWidth) * srcHeight;
    uint32_t fitW = dstWidth;
    uint32_t fitH = dstHeight;
    if (lhs > rhs) {
        fitW = dstWidth;
        fitH = static_cast<uint32_t>((static_cast<uint64_t>(dstWidth) * srcHeight) / srcWidth);
    } else if (rhs > lhs) {
        fitH = dstHeight;
        fitW = static_cast<uint32_t>((static_cast<uint64_t>(dstHeight) * srcWidth) / srcHeight);
    }
    fitW = std::max(2u, std::min(dstWidth, fitW & ~1u));
    fitH = std::max(2u, std::min(dstHeight, fitH & ~1u));
    const uint32_t offsetX = ((dstWidth - fitW) / 2u) & ~1u;
    const uint32_t offsetY = ((dstHeight - fitH) / 2u) & ~1u;

    // Fill letterbox/pillarbox background with neutral dark graphite if needed.
    if (fitW != dstWidth || fitH != dstHeight) {
        for (uint32_t y = 0; y < dstHeight; ++y) {
            std::memset(dstY + static_cast<size_t>(y) * dstStrideBytes, kColorGraphiteBg.y, dstWidth);
        }
        const uint32_t uvH = dstHeight / 2;
        for (uint32_t r = 0; r < uvH; ++r) {
            std::memset(dstUV + static_cast<size_t>(r) * dstStrideBytes, 128, dstWidth);
        }
    }

    // Nearest-neighbor scale for Y plane (fast, crisp, zero allocations on Frame Server thread).
    for (uint32_t dy = 0; dy < fitH; ++dy) {
        const uint32_t sy = static_cast<uint32_t>((static_cast<uint64_t>(dy) * srcHeight) / fitH);
        const uint8_t* sRow = srcY + static_cast<size_t>(sy) * srcStrideBytes;
        uint8_t* dRow = dstY + static_cast<size_t>(offsetY + dy) * dstStrideBytes + offsetX;
        for (uint32_t dx = 0; dx < fitW; ++dx) {
            const uint32_t sx = static_cast<uint32_t>((static_cast<uint64_t>(dx) * srcWidth) / fitW);
            dRow[dx] = sRow[sx];
        }
    }

    // Scale interleaved UV plane (each pair is 2 bytes).
    const uint32_t fitUvH = fitH / 2;
    const uint32_t fitUvW = fitW / 2;
    const uint32_t srcUvH = srcHeight / 2;
    const uint32_t srcUvW = srcWidth / 2;
    const uint32_t offsetUvY = offsetY / 2;
    const uint32_t offsetUvXBytes = offsetX;
    for (uint32_t dy = 0; dy < fitUvH; ++dy) {
        const uint32_t sy = static_cast<uint32_t>((static_cast<uint64_t>(dy) * srcUvH) / fitUvH);
        const uint8_t* sRow = srcUV + static_cast<size_t>(sy) * srcStrideBytes;
        uint8_t* dRow = dstUV + static_cast<size_t>(offsetUvY + dy) * dstStrideBytes + offsetUvXBytes;
        for (uint32_t dx = 0; dx < fitUvW; ++dx) {
            const uint32_t sx = static_cast<uint32_t>((static_cast<uint64_t>(dx) * srcUvW) / fitUvW);
            dRow[dx * 2] = sRow[sx * 2];
            dRow[dx * 2 + 1] = sRow[sx * 2 + 1];
        }
    }
    return true;
}

FrameSourceRouter::FrameSourceRouter() = default;

void FrameSourceRouter::SetDiagnosticMode(bool enabled) noexcept {
    std::lock_guard<std::mutex> lock(mutex_);
    diagnosticMode_ = enabled;
}

bool FrameSourceRouter::IsDiagnosticMode() const noexcept {
    std::lock_guard<std::mutex> lock(mutex_);
    return diagnosticMode_;
}

void FrameSourceRouter::SetSharedMemoryReader(SharedMemoryFrameReader* reader) noexcept {
    std::lock_guard<std::mutex> lock(mutex_);
    sharedReader_ = reader;
}

bool FrameSourceRouter::ProduceNextFrame(
    const VideoFormat& requestedFormat,
    uint8_t* dst,
    size_t dstCapacityBytes,
    uint32_t dstStrideBytes,
    int64_t timestampHns,
    FrameMetadata& outMeta) {
    if (!ValidateDestinationBuffer(requestedFormat, dst, dstCapacityBytes, dstStrideBytes)) {
        return false;
    }

    std::lock_guard<std::mutex> lock(mutex_);
    const int64_t duration = requestedFormat.FrameDurationHns();
    int64_t effectiveTs = timestampHns;
    if (lastTimestampHns_ >= 0 && effectiveTs <= lastTimestampHns_) {
        effectiveTs = lastTimestampHns_ + duration;
    }
    lastTimestampHns_ = effectiveTs;

    // 1. Live authorized external frames ALWAYS take precedence over diagnostic mode and standby.
    FrameMetadata extMeta{};
    if (sharedReader_) {
        uint32_t streamGen = 0;
        uint32_t rotDeg = 0;
        const SharedFrameReadStatus status = sharedReader_->TryReadLatestEx(
            sharedScratch_, effectiveTs, externalMaxAgeHns_, extMeta, streamGen, rotDeg);

        if (status == SharedFrameReadStatus::FrameOk) {
            if (ScaleAndCopyNv12PreserveAspect(
                    sharedScratch_.data(),
                    sharedScratch_.size(),
                    extMeta.width,
                    extMeta.height,
                    extMeta.strideBytes,
                    dst,
                    dstCapacityBytes,
                    requestedFormat.width,
                    requestedFormat.height,
                    dstStrideBytes)) {
                // Save bounded copy of latest valid decoded frame for transient contention/jitter protection.
                const size_t requiredSrcBytes = static_cast<size_t>(extMeta.strideBytes) * extMeta.height * 3 / 2;
                if (requiredSrcBytes <= kMaxFramePayloadBytes && requiredSrcBytes <= sharedScratch_.size()) {
                    if (lastValidFrame_.size() != requiredSrcBytes) {
                        lastValidFrame_.resize(requiredSrcBytes);
                    }
                    std::memcpy(lastValidFrame_.data(), sharedScratch_.data(), requiredSrcBytes);
                    lastValidMeta_ = extMeta;
                    lastValidGeneration_ = streamGen;
                    lastValidSeenHns_ = effectiveTs;
                    hasLastValidFrame_ = true;
                }
                outMeta = extMeta;
                outMeta.width = requestedFormat.width;
                outMeta.height = requestedFormat.height;
                outMeta.strideBytes = dstStrideBytes;
                outMeta.sourceKind = FrameSourceKind::ExternalDecoded;
                outMeta.availability = FrameAvailability::Active;
                outMeta.timestampHns = effectiveTs;
                outMeta.durationHns = duration;
                return true;
            }
        } else if (status == SharedFrameReadStatus::ProducerStopped) {
            // Immediate invalidation on explicit stop / session end / missing mapping (zero grace period).
            if (hasLastValidFrame_) {
                lastValidFrame_.clear();
                lastValidMeta_ = {};
                lastValidGeneration_ = 0;
                lastValidSeenHns_ = -1;
                hasLastValidFrame_ = false;
                ++standbyTransitionCount_;
            }
        } else if (hasLastValidFrame_ && lastValidSeenHns_ >= 0 &&
                   effectiveTs >= lastValidSeenHns_ &&
                   (effectiveTs - lastValidSeenHns_) <= externalMaxAgeHns_) {
            // Transient seqlock contention or brief jitter while producer is still active -> hold last valid frame.
            if (ScaleAndCopyNv12PreserveAspect(
                    lastValidFrame_.data(),
                    lastValidFrame_.size(),
                    lastValidMeta_.width,
                    lastValidMeta_.height,
                    lastValidMeta_.strideBytes,
                    dst,
                    dstCapacityBytes,
                    requestedFormat.width,
                    requestedFormat.height,
                    dstStrideBytes)) {
                ++transientHoldCount_;
                outMeta = lastValidMeta_;
                outMeta.width = requestedFormat.width;
                outMeta.height = requestedFormat.height;
                outMeta.strideBytes = dstStrideBytes;
                outMeta.sourceKind = FrameSourceKind::ExternalDecoded;
                outMeta.availability = FrameAvailability::Active;
                outMeta.timestampHns = effectiveTs;
                outMeta.durationHns = duration;
                return true;
            }
        } else if (hasLastValidFrame_) {
            // Grace period expired -> clear cached private frame and transition to standby.
            lastValidFrame_.clear();
            lastValidMeta_ = {};
            lastValidGeneration_ = 0;
            lastValidSeenHns_ = -1;
            hasLastValidFrame_ = false;
            ++standbyTransitionCount_;
        }
    }

    // 2. Check in-process latest-frame slot (used by unit tests and direct injection).
    if (externalSlot_.TryCopyLatest(dst, dstCapacityBytes, effectiveTs, externalMaxAgeHns_, extMeta) &&
        extMeta.width == requestedFormat.width &&
        extMeta.height == requestedFormat.height &&
        extMeta.strideBytes == dstStrideBytes &&
        extMeta.format == requestedFormat.format) {
        extMeta.timestampHns = effectiveTs;
        extMeta.durationHns = duration;
        outMeta = extMeta;
        return true;
    }

    // 3. Diagnostic mode only runs when no valid live external frame is available.
    if (diagnosticMode_) {
        return synthetic_.FillFrame(requestedFormat, dst, dstCapacityBytes, dstStrideBytes, effectiveTs, outMeta);
    }

    // 4. Standby fallback.
    return standby_.FillFrame(requestedFormat, dst, dstCapacityBytes, dstStrideBytes, effectiveTs, outMeta);
}

void FrameSourceRouter::Reset() noexcept {
    std::lock_guard<std::mutex> lock(mutex_);
    lastTimestampHns_ = -1;
    standby_.Reset();
    synthetic_.Reset();
    externalSlot_.Clear();
    lastValidFrame_.clear();
    lastValidMeta_ = {};
    lastValidGeneration_ = 0;
    lastValidSeenHns_ = -1;
    hasLastValidFrame_ = false;
}

namespace {
std::wstring DefaultSharedFramePath() {
#ifdef _WIN32
    PWSTR programData = nullptr;
    if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_ProgramData, 0, nullptr, &programData)) && programData) {
        std::wstring path(programData);
        CoTaskMemFree(programData);
        if (!path.empty() && path.back() != L'\\' && path.back() != L'/') {
            path.push_back(L'\\');
        }
        path += L"ProjectNexus\\vcam-frame.bin";
        return path;
    }
    return L"C:\\ProgramData\\ProjectNexus\\vcam-frame.bin";
#else
    return L"";
#endif
}
} // namespace

SharedMemoryFrameReader::SharedMemoryFrameReader()
    : backingFilePath_(DefaultSharedFramePath()) {}

SharedMemoryFrameReader::SharedMemoryFrameReader(std::wstring backingFilePath)
    : backingFilePath_(std::move(backingFilePath)) {}

SharedMemoryFrameReader::~SharedMemoryFrameReader() {
    Close();
}

void SharedMemoryFrameReader::Close() noexcept {
#ifdef _WIN32
    if (viewPtr_) {
        UnmapViewOfFile(viewPtr_);
        viewPtr_ = nullptr;
    }
    if (mappingHandle_) {
        CloseHandle(static_cast<HANDLE>(mappingHandle_));
        mappingHandle_ = nullptr;
    }
    if (fileHandle_) {
        CloseHandle(static_cast<HANDLE>(fileHandle_));
        fileHandle_ = nullptr;
    }
#endif
}

bool SharedMemoryFrameReader::EnsureMappedLocked(int64_t nowHns) noexcept {
#ifdef _WIN32
    if (viewPtr_) return true;
    if (backingFilePath_.empty()) return false;

    // Throttle open retries when no publisher is running (~4 checks/sec max).
    if (lastOpenAttemptHns_ >= 0 && nowHns >= lastOpenAttemptHns_ && (nowHns - lastOpenAttemptHns_) < 2'500'000LL) {
        return false;
    }
    lastOpenAttemptHns_ = nowHns;

    HANDLE hFile = CreateFileW(
        backingFilePath_.c_str(),
        GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT,
        nullptr);
    if (hFile == INVALID_HANDLE_VALUE) {
        return false;
    }

    // Reject symlinks / reparse points to prevent path redirection attacks.
    BY_HANDLE_FILE_INFORMATION info{};
    if (!GetFileInformationByHandle(hFile, &info) ||
        (info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0 ||
        (info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) {
        CloseHandle(hFile);
        return false;
    }

    LARGE_INTEGER fileSize{};
    if (!GetFileSizeEx(hFile, &fileSize) ||
        static_cast<uint64_t>(fileSize.QuadPart) < sizeof(SharedFrameHeader) ||
        static_cast<uint64_t>(fileSize.QuadPart) < kSharedFrameMappingTotalBytes) {
        CloseHandle(hFile);
        return false;
    }

    HANDLE hMap = CreateFileMappingW(hFile, nullptr, PAGE_READONLY, 0, 0, nullptr);
    if (!hMap) {
        CloseHandle(hFile);
        return false;
    }

    void* view = MapViewOfFile(hMap, FILE_MAP_READ, 0, 0, kSharedFrameMappingTotalBytes);
    if (!view) {
        CloseHandle(hMap);
        CloseHandle(hFile);
        return false;
    }

    fileHandle_ = hFile;
    mappingHandle_ = hMap;
    viewPtr_ = static_cast<const uint8_t*>(view);
    return true;
#else
    (void)nowHns;
    return false;
#endif
}

SharedFrameReadStatus SharedMemoryFrameReader::TryReadLatestEx(
    std::vector<uint8_t>& outBuffer,
    int64_t nowHns,
    int64_t maxAgeHns,
    FrameMetadata& outMeta,
    uint32_t& outStreamGeneration,
    uint32_t& outRotationDegrees) noexcept {
#ifdef _WIN32
    std::lock_guard<std::mutex> lock(mutex_);
    if (!EnsureMappedLocked(nowHns)) {
        return SharedFrameReadStatus::ProducerStopped;
    }

    const uint8_t* base = viewPtr_;
    bool sawContention = false;
    bool sawStale = false;
    for (int attempt = 0; attempt < kMaxSeqlockReadRetries; ++attempt) {
        SharedFrameHeader before{};
        std::memcpy(&before, base, sizeof(SharedFrameHeader));
        std::atomic_thread_fence(std::memory_order_acquire);

        if (before.magic != kSharedFrameMagic || before.version != kSharedFrameVersion) {
            return SharedFrameReadStatus::ProducerStopped;
        }
        // Distinguish mid-write (odd sequence) from explicit stop (even sequence + producerState == 0).
        if ((before.sequence & 1ULL) != 0ULL) {
            sawContention = true;
            YieldProcessor();
            continue;
        }
        if (before.producerState != 1u) {
            return SharedFrameReadStatus::ProducerStopped;
        }

        if (!ValidateSharedFrameHeader(before, nowHns, maxAgeHns)) {
            if (maxAgeHns > 0 && nowHns >= before.timestampHns && (nowHns - before.timestampHns) > maxAgeHns) {
                sawStale = true;
                return SharedFrameReadStatus::Stale;
            }
            return SharedFrameReadStatus::ProducerStopped;
        }

        const size_t payloadLen = static_cast<size_t>(before.payloadBytes);
        if (payloadLen > kMaxFramePayloadBytes) {
            return SharedFrameReadStatus::ProducerStopped;
        }

        try {
            if (outBuffer.size() < payloadLen) {
                outBuffer.resize(payloadLen);
            }
            std::memcpy(outBuffer.data(), base + sizeof(SharedFrameHeader), payloadLen);
        } catch (...) {
            return SharedFrameReadStatus::TransientContention;
        }

        std::atomic_thread_fence(std::memory_order_acquire);
        SharedFrameHeader after{};
        std::memcpy(&after, base, sizeof(SharedFrameHeader));

        if (after.sequence == before.sequence &&
            after.producerState == 1u &&
            (after.sequence & 1ULL) == 0ULL &&
            after.payloadBytes == before.payloadBytes &&
            after.width == before.width &&
            after.height == before.height &&
            after.strideBytes == before.strideBytes) {
            outMeta.width = before.width;
            outMeta.height = before.height;
            outMeta.strideBytes = before.strideBytes;
            outMeta.format = PixelFormat::NV12;
            outMeta.sourceKind = FrameSourceKind::ExternalDecoded;
            outMeta.availability = FrameAvailability::Active;
            outMeta.sequence = before.sequence;
            outMeta.timestampHns = before.timestampHns;
            outStreamGeneration = before.streamGeneration;
            outRotationDegrees = before.rotationDegrees;
            return SharedFrameReadStatus::FrameOk;
        }
        // Writer was active during read; yield briefly and retry up to kMaxSeqlockReadRetries.
        sawContention = true;
        YieldProcessor();
    }
    if (sawStale) return SharedFrameReadStatus::Stale;
    return sawContention ? SharedFrameReadStatus::TransientContention : SharedFrameReadStatus::ProducerStopped;
#else
    (void)outBuffer; (void)nowHns; (void)maxAgeHns;
    (void)outMeta; (void)outStreamGeneration; (void)outRotationDegrees;
    return SharedFrameReadStatus::ProducerStopped;
#endif
}

} // namespace nexus::vcam
