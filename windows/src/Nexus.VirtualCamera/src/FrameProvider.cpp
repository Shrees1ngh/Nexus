#include "nexus_vcam/FrameProvider.h"

#include <algorithm>
#include <array>
#include <cstdio>
#include <cstring>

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

FrameSourceRouter::FrameSourceRouter() = default;

void FrameSourceRouter::SetDiagnosticMode(bool enabled) noexcept {
    std::lock_guard<std::mutex> lock(mutex_);
    diagnosticMode_ = enabled;
}

bool FrameSourceRouter::IsDiagnosticMode() const noexcept {
    std::lock_guard<std::mutex> lock(mutex_);
    return diagnosticMode_;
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

    if (diagnosticMode_) {
        return synthetic_.FillFrame(requestedFormat, dst, dstCapacityBytes, dstStrideBytes, effectiveTs, outMeta);
    }

    // Prefer fresh external decoded frame if available; otherwise fall back safely to standby.
    FrameMetadata extMeta{};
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

    return standby_.FillFrame(requestedFormat, dst, dstCapacityBytes, dstStrideBytes, effectiveTs, outMeta);
}

void FrameSourceRouter::Reset() noexcept {
    std::lock_guard<std::mutex> lock(mutex_);
    lastTimestampHns_ = -1;
    standby_.Reset();
    synthetic_.Reset();
    externalSlot_.Clear();
}

} // namespace nexus::vcam
