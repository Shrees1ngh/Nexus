#include "nexus_vcam/FrameProvider.h"
#include "nexus_vcam/SharedMemoryFrameProtocol.h"

#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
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

// Rec. 601 studio-range colors matching Nexus Graphite & Citron branding.
constexpr YuvColor kColorGraphiteBg = {20, 128, 128};   // #141617 dark graphite
constexpr YuvColor kColorCardBg     = {34, 128, 127};   // #212527 rounded badge fill
constexpr YuvColor kColorBadgeEdge  = {54, 129, 127};   // #363C3E subtle badge border
constexpr YuvColor kColorCitron     = {212, 96, 134};   // #DCE39F Nexus Citron dot
constexpr YuvColor kColorLogoWhite  = {235, 127, 128};  // #F0F1E9 Nexus mark white
constexpr YuvColor kColorTextLight  = {235, 128, 128};  // Crisp light text
constexpr YuvColor kColorTextMuted  = {172, 129, 127};  // Secondary text

struct LogoPoint {
    float x;
    float y;
};

// Official Nexus mark silhouette in 480x320 logical viewport.
constexpr LogoPoint kNexusLogoPoints[] = {
    {199.33f, 76.75f}, {201.93f, 76.67f}, {204.54f, 76.69f}, {207.1f, 76.99f},
    {209.71f, 77.05f}, {212.26f, 77.38f}, {214.8f, 77.74f}, {217.34f, 78.13f},
    {219.83f, 78.72f}, {222.35f, 79.21f}, {224.82f, 79.92f}, {227.24f, 80.81f},
    {229.66f, 81.69f}, {232.04f, 82.69f}, {234.42f, 83.71f}, {236.68f, 84.96f},
    {238.98f, 86.17f}, {241.15f, 87.57f}, {243.29f, 89.03f}, {245.35f, 90.6f},
    {247.4f, 92.17f}, {249.33f, 93.92f}, {251.19f, 95.77f}, {253.02f, 97.63f},
    {254.71f, 99.6f}, {256.39f, 101.57f}, {257.95f, 103.64f}, {259.42f, 105.77f},
    {260.85f, 107.92f}, {262.27f, 110.08f}, {263.59f, 112.31f}, {264.89f, 114.55f},
    {266.16f, 116.81f}, {267.35f, 119.12f}, {268.53f, 121.44f}, {269.67f, 123.78f},
    {270.72f, 126.15f}, {271.84f, 128.49f}, {272.88f, 130.86f}, {273.88f, 133.24f},
    {274.88f, 135.63f}, {275.89f, 138.01f}, {276.93f, 140.38f}, {277.93f, 142.76f},
    {278.93f, 145.14f}, {279.93f, 147.53f}, {280.92f, 149.91f}, {281.92f, 152.3f},
    {282.94f, 154.67f}, {283.83f, 157.1f}, {284.86f, 159.47f}, {285.97f, 161.82f},
    {287.0f, 164.18f}, {288.09f, 166.52f}, {289.18f, 168.85f}, {290.46f, 171.1f},
    {291.66f, 173.41f}, {293.07f, 175.58f}, {294.51f, 177.72f}, {296.02f, 179.82f},
    {297.67f, 181.82f}, {299.52f, 183.66f}, {301.53f, 185.29f}, {303.78f, 186.56f},
    {306.09f, 187.67f}, {308.58f, 188.27f}, {311.12f, 188.56f}, {313.66f, 188.23f},
    {316.12f, 187.54f}, {318.47f, 186.48f}, {320.59f, 185.01f}, {322.45f, 183.18f},
    {324.08f, 181.17f}, {325.45f, 178.97f}, {326.6f, 176.64f}, {327.6f, 174.26f},
    {328.39f, 171.81f}, {329.11f, 169.34f}, {329.78f, 166.86f}, {330.18f, 164.33f},
    {330.55f, 161.78f}, {330.9f, 159.24f}, {331.23f, 156.69f}, {331.32f, 154.09f},
    {331.59f, 151.53f}, {331.62f, 148.92f}, {331.62f, 146.3f}, {331.62f, 143.68f},
    {331.62f, 141.06f}, {331.59f, 138.45f}, {331.3f, 135.89f}, {331.5f, 133.48f},
    {333.66f, 132.9f}, {336.19f, 133.18f}, {338.73f, 133.55f}, {341.25f, 134.04f},
    {343.74f, 134.65f}, {346.2f, 135.43f}, {348.58f, 136.43f}, {350.95f, 137.47f},
    {353.27f, 138.63f}, {355.43f, 140.05f}, {357.5f, 141.61f}, {359.49f, 143.27f},
    {361.34f, 145.11f}, {362.98f, 147.12f}, {364.41f, 149.27f}, {365.64f, 151.56f},
    {366.79f, 153.89f}, {367.61f, 156.32f}, {368.31f, 158.79f}, {368.74f, 161.33f},
    {369.06f, 163.87f}, {369.39f, 166.42f}, {369.42f, 169.04f}, {369.36f, 171.65f},
    {369.06f, 174.2f}, {368.69f, 176.74f}, {368.27f, 179.28f}, {367.62f, 181.75f},
    {366.96f, 184.23f}, {366.38f, 186.73f}, {365.53f, 189.16f}, {364.67f, 191.6f},
    {363.67f, 193.98f}, {362.63f, 196.34f}, {361.41f, 198.63f}, {360.19f, 200.92f},
    {358.91f, 203.17f}, {357.47f, 205.32f}, {355.9f, 207.39f}, {354.31f, 209.43f},
    {352.59f, 211.37f}, {350.75f, 213.23f}, {348.9f, 215.08f}, {347.01f, 216.89f},
    {344.97f, 218.47f}, {342.82f, 219.92f}, {340.66f, 221.35f}, {338.42f, 222.65f},
    {336.11f, 223.84f}, {333.77f, 224.97f}, {331.39f, 225.99f}, {328.96f, 226.85f},
    {326.52f, 227.68f}, {324.02f, 228.27f}, {321.54f, 228.88f}, {319.0f, 229.3f},
    {316.46f, 229.65f}, {313.89f, 229.88f}, {311.3f, 230.01f}, {308.68f, 230.02f},
    {306.07f, 230.0f}, {303.49f, 229.81f}, {300.9f, 229.63f}, {298.37f, 229.22f},
    {295.88f, 228.6f}, {293.39f, 227.99f}, {290.92f, 227.29f}, {288.5f, 226.39f},
    {286.12f, 225.41f}, {283.78f, 224.27f}, {281.45f, 223.11f}, {279.23f, 221.78f},
    {277.1f, 220.32f}, {275.01f, 218.8f}, {273.04f, 217.1f}, {271.1f, 215.38f},
    {269.24f, 213.54f}, {267.41f, 211.67f}, {265.74f, 209.69f}, {264.09f, 207.69f},
    {262.47f, 205.67f}, {260.98f, 203.56f}, {259.43f, 201.48f}, {258.1f, 199.26f},
    {256.69f, 197.09f}, {255.37f, 194.86f}, {254.19f, 192.55f}, {252.9f, 190.3f},
    {251.73f, 187.98f}, {250.58f, 185.64f}, {249.43f, 183.31f}, {248.41f, 180.93f},
    {247.35f, 178.57f}, {246.31f, 176.2f}, {245.36f, 173.8f}, {244.37f, 171.41f},
    {243.37f, 169.03f}, {242.38f, 166.64f}, {241.49f, 164.22f}, {240.55f, 161.82f},
    {239.61f, 159.41f}, {238.71f, 157.0f}, {237.73f, 154.61f}, {236.74f, 152.22f},
    {235.75f, 149.83f}, {234.79f, 147.44f}, {233.84f, 145.04f}, {232.68f, 142.71f},
    {231.54f, 140.37f}, {230.39f, 138.04f}, {229.2f, 135.72f}, {227.91f, 133.48f},
    {226.55f, 131.27f}, {225.11f, 129.13f}, {223.49f, 127.1f}, {221.83f, 125.12f},
    {219.98f, 123.27f}, {218.01f, 121.59f}, {215.95f, 120.02f}, {213.7f, 118.73f},
    {211.34f, 117.68f}, {208.9f, 116.86f}, {206.4f, 116.3f}, {203.83f, 116.09f},
    {201.25f, 115.95f}, {198.71f, 116.26f}, {196.17f, 116.64f}, {193.67f, 117.23f},
    {191.23f, 118.03f}, {188.82f, 118.94f}, {186.56f, 120.21f}, {184.33f, 121.52f},
    {182.2f, 122.99f}, {180.19f, 124.62f}, {178.33f, 126.45f}, {176.49f, 128.32f},
    {174.84f, 130.31f}, {173.27f, 132.37f}, {171.83f, 134.53f}, {170.53f, 136.76f},
    {169.25f, 139.01f}, {168.08f, 141.34f}, {166.91f, 143.66f}, {165.91f, 146.04f},
    {164.95f, 148.44f}, {164.03f, 150.85f}, {163.17f, 153.28f}, {162.41f, 155.73f},
    {161.62f, 158.19f}, {160.77f, 160.62f}, {160.07f, 163.09f}, {159.49f, 165.6f},
    {158.82f, 168.07f}, {158.17f, 170.55f}, {157.69f, 173.08f}, {157.05f, 175.56f},
    {156.62f, 178.09f}, {156.02f, 180.58f}, {155.59f, 183.11f}, {155.19f, 185.65f},
    {154.73f, 188.17f}, {154.21f, 190.68f}, {153.85f, 193.22f}, {153.61f, 195.79f},
    {153.37f, 198.37f}, {153.06f, 200.92f}, {152.7f, 203.46f}, {152.35f, 206.0f},
    {152.09f, 208.56f}, {151.96f, 211.16f}, {151.65f, 213.72f}, {151.59f, 216.32f},
    {151.29f, 218.88f}, {151.26f, 221.49f}, {151.23f, 224.1f}, {150.93f, 226.66f},
    {150.9f, 229.27f}, {150.9f, 231.89f}, {150.87f, 234.49f}, {150.34f, 236.76f},
    {148.04f, 236.86f}, {145.48f, 236.65f}, {142.94f, 236.28f}, {140.42f, 235.76f},
    {137.95f, 235.09f}, {135.49f, 234.36f}, {133.11f, 233.35f}, {130.73f, 232.33f},
    {128.43f, 231.13f}, {126.18f, 229.85f}, {124.13f, 228.27f}, {122.13f, 226.63f},
    {120.15f, 224.95f}, {118.45f, 223.01f}, {116.83f, 220.98f}, {115.3f, 218.9f},
    {113.99f, 216.66f}, {112.82f, 214.34f}, {111.81f, 211.96f}, {110.93f, 209.54f},
    {110.24f, 207.07f}, {109.73f, 204.55f}, {109.24f, 202.04f}, {109.15f, 199.44f},
    {109.12f, 196.83f}, {109.02f, 194.32f}, {109.13f, 191.73f}, {109.18f, 189.12f},
    {109.5f, 186.57f}, {109.86f, 184.03f}, {110.22f, 181.49f}, {110.58f, 178.94f},
    {110.94f, 176.4f}, {111.36f, 173.86f}, {111.96f, 171.38f}, {112.43f, 168.85f},
    {113.04f, 166.37f}, {113.6f, 163.86f}, {114.21f, 161.36f}, {114.91f, 158.89f},
    {115.62f, 156.42f}, {116.33f, 153.96f}, {117.11f, 151.5f}, {117.94f, 149.06f},
    {118.81f, 146.63f}, {119.66f, 144.19f}, {120.65f, 141.81f}, {121.54f, 139.39f},
    {122.67f, 137.05f}, {123.69f, 134.67f}, {124.7f, 132.29f}, {125.86f, 129.97f},
    {127.04f, 127.64f}, {128.21f, 125.32f}, {129.48f, 123.06f}, {130.7f, 120.77f},
    {132.1f, 118.59f}, {133.41f, 116.36f}, {134.83f, 114.2f}, {136.28f, 112.05f},
    {137.84f, 109.98f}, {139.34f, 107.88f}, {140.98f, 105.88f}, {142.67f, 103.91f},
    {144.46f, 102.01f}, {146.31f, 100.15f}, {148.16f, 98.3f}, {150.02f, 96.47f},
    {152.01f, 94.81f}, {154.02f, 93.17f}, {156.05f, 91.56f}, {158.17f, 90.09f},
    {160.32f, 88.65f}, {162.51f, 87.26f}, {164.78f, 86.01f}, {167.07f, 84.8f},
    {169.45f, 83.77f}, {171.78f, 82.63f}, {174.19f, 81.7f}, {176.64f, 80.9f},
    {179.07f, 80.05f}, {181.54f, 79.35f}, {184.05f, 78.81f}, {186.56f, 78.28f},
    {189.07f, 77.78f}, {191.61f, 77.4f}, {194.18f, 77.16f}, {196.77f, 77.01f}
};

float RoundedBoxSdf(float px, float py, float halfW, float halfH, float radius) noexcept {
    const float qx = std::abs(px) - (halfW - radius);
    const float qy = std::abs(py) - (halfH - radius);
    const float ox = std::max(qx, 0.0f);
    const float oy = std::max(qy, 0.0f);
    return std::sqrt(ox * ox + oy * oy) + std::min(std::max(qx, qy), 0.0f) - radius;
}

YuvColor BlendYuv(YuvColor a, YuvColor b, float t) noexcept {
    const float clamped = std::clamp(t, 0.0f, 1.0f);
    const float inv = 1.0f - clamped;
    return {
        static_cast<uint8_t>(a.y * inv + b.y * clamped + 0.5f),
        static_cast<uint8_t>(a.u * inv + b.u * clamped + 0.5f),
        static_cast<uint8_t>(a.v * inv + b.v * clamped + 0.5f)
    };
}

void RenderNexusLogoStandbyNv12(uint32_t w, uint32_t h, std::vector<uint8_t>& outTightNv12) {
    const size_t yCount = static_cast<size_t>(w) * h;
    const size_t totalBytes = yCount * 3 / 2;
    outTightNv12.resize(totalBytes);

    uint8_t* yPlane = outTightNv12.data();
    uint8_t* uvPlane = outTightNv12.data() + yCount;
    std::memset(yPlane, kColorGraphiteBg.y, yCount);
    std::memset(uvPlane, 128, yCount / 2);

    // Subtle centered rounded-square badge matching nexus_logo.png proportions.
    const float badgeSize = static_cast<float>(h) * 0.44f;
    const float badgeHalf = badgeSize * 0.5f;
    const float badgeRadius = badgeSize * 0.23f;
    const float cx = static_cast<float>(w) * 0.5f;
    const float cy = static_cast<float>(h) * 0.5f;

    // Map Nexus mark viewport (center ~(240.08, 154.62), span ~262x164) comfortably inside the badge.
    const float scale = (badgeSize * 0.72f) / 262.0f;
    const float logoOriginX = 240.08f;
    const float logoOriginY = 154.62f;

    std::array<LogoPoint, std::size(kNexusLogoPoints)> poly{};
    for (size_t i = 0; i < std::size(kNexusLogoPoints); ++i) {
        poly[i].x = cx + (kNexusLogoPoints[i].x - logoOriginX) * scale;
        poly[i].y = cy + (kNexusLogoPoints[i].y - logoOriginY) * scale;
    }

    const float dotCx = cx + (349.127f - logoOriginX) * scale;
    const float dotCy = cy + (94.392f - logoOriginY) * scale;
    const float dotR = 22.016f * scale;

    const uint32_t x0 = static_cast<uint32_t>(std::max(0.0f, std::floor(cx - badgeHalf - 3.0f))) & ~1u;
    const uint32_t y0 = static_cast<uint32_t>(std::max(0.0f, std::floor(cy - badgeHalf - 3.0f))) & ~1u;
    const uint32_t x1 = std::min(w, (static_cast<uint32_t>(std::ceil(cx + badgeHalf + 3.0f)) + 1u) & ~1u);
    const uint32_t y1 = std::min(h, (static_cast<uint32_t>(std::ceil(cy + badgeHalf + 3.0f)) + 1u) & ~1u);

    const uint32_t roiW = x1 > x0 ? (x1 - x0) : 0;
    const uint32_t roiH = y1 > y0 ? (y1 - y0) : 0;
    if (roiW == 0 || roiH == 0) return;

    // 4x4 subpixel horizontal coverage buffer for smooth anti-aliased polygon fill inside the badge.
    constexpr int kSub = 4;
    std::vector<uint8_t> polyCov(static_cast<size_t>(roiW) * roiH, 0);
    std::vector<float> hits;
    hits.reserve(16);

    for (uint32_t ry = 0; ry < roiH; ++ry) {
        const float pyBase = static_cast<float>(y0 + ry);
        for (int sy = 0; sy < kSub; ++sy) {
            const float sampleY = pyBase + (static_cast<float>(sy) + 0.5f) / static_cast<float>(kSub);
            hits.clear();
            for (size_t i = 0, j = poly.size() - 1; i < poly.size(); j = i++) {
                const float yi = poly[i].y;
                const float yj = poly[j].y;
                if ((yi > sampleY) != (yj > sampleY)) {
                    const float xHit = poly[j].x + (sampleY - yj) * (poly[i].x - poly[j].x) / (yi - yj);
                    hits.push_back(xHit);
                }
            }
            if (hits.size() < 2) continue;
            std::sort(hits.begin(), hits.end());
            for (size_t k = 0; k + 1 < hits.size(); k += 2) {
                const float spanStart = hits[k];
                const float spanEnd = hits[k + 1];
                const int pxStart = std::max(0, static_cast<int>(std::floor(spanStart)) - static_cast<int>(x0));
                const int pxEnd = std::min(static_cast<int>(roiW) - 1, static_cast<int>(std::floor(spanEnd)) - static_cast<int>(x0));
                for (int rx = pxStart; rx <= pxEnd; ++rx) {
                    const float px = static_cast<float>(x0 + static_cast<uint32_t>(rx));
                    int inside = 0;
                    for (int sx = 0; sx < kSub; ++sx) {
                        const float sampleX = px + (static_cast<float>(sx) + 0.5f) / static_cast<float>(kSub);
                        if (sampleX >= spanStart && sampleX <= spanEnd) ++inside;
                    }
                    polyCov[static_cast<size_t>(ry) * roiW + static_cast<size_t>(rx)] =
                        static_cast<uint8_t>(polyCov[static_cast<size_t>(ry) * roiW + static_cast<size_t>(rx)] + inside);
                }
            }
        }
    }

    // Store ROI U/V at full res briefly so 2x2 chroma downsampling is clean and artifact-free.
    std::vector<uint8_t> roiU(static_cast<size_t>(roiW) * roiH, kColorGraphiteBg.u);
    std::vector<uint8_t> roiV(static_cast<size_t>(roiW) * roiH, kColorGraphiteBg.v);

    for (uint32_t ry = 0; ry < roiH; ++ry) {
        const float py = static_cast<float>(y0 + ry) + 0.5f;
        uint8_t* yRow = yPlane + static_cast<size_t>(y0 + ry) * w + x0;
        for (uint32_t rx = 0; rx < roiW; ++rx) {
            const float px = static_cast<float>(x0 + rx) + 0.5f;
            const float boxDist = RoundedBoxSdf(px - cx, py - cy, badgeHalf, badgeHalf, badgeRadius);
            const float boxAlpha = std::clamp(0.5f - boxDist, 0.0f, 1.0f);
            YuvColor pixel = BlendYuv(kColorGraphiteBg, kColorCardBg, boxAlpha);

            // Subtle 1px inner border on the rounded badge.
            const float borderAlpha = std::clamp(1.0f - std::abs(boxDist + 0.6f), 0.0f, 1.0f) * 0.65f;
            if (borderAlpha > 0.0f) {
                pixel = BlendYuv(pixel, kColorBadgeEdge, borderAlpha);
            }

            const float markAlpha = static_cast<float>(polyCov[static_cast<size_t>(ry) * roiW + rx]) / 16.0f;
            if (markAlpha > 0.0f) {
                pixel = BlendYuv(pixel, kColorLogoWhite, markAlpha);
            }

            const float dx = px - dotCx;
            const float dy = py - dotCy;
            const float dotDist = std::sqrt(dx * dx + dy * dy) - dotR;
            const float dotAlpha = std::clamp(0.5f - dotDist, 0.0f, 1.0f);
            if (dotAlpha > 0.0f) {
                pixel = BlendYuv(pixel, kColorCitron, dotAlpha);
            }

            yRow[rx] = pixel.y;
            const size_t rIdx = static_cast<size_t>(ry) * roiW + rx;
            roiU[rIdx] = pixel.u;
            roiV[rIdx] = pixel.v;
        }
    }

    for (uint32_t ry = 0; ry + 1 < roiH; ry += 2) {
        const uint32_t uvY = (y0 + ry) / 2;
        uint8_t* uvRow = uvPlane + static_cast<size_t>(uvY) * w + x0;
        const size_t r0 = static_cast<size_t>(ry) * roiW;
        const size_t r1 = static_cast<size_t>(ry + 1) * roiW;
        for (uint32_t rx = 0; rx + 1 < roiW; rx += 2) {
            const uint32_t uSum = roiU[r0 + rx] + roiU[r0 + rx + 1] + roiU[r1 + rx] + roiU[r1 + rx + 1];
            const uint32_t vSum = roiV[r0 + rx] + roiV[r0 + rx + 1] + roiV[r1 + rx] + roiV[r1 + rx + 1];
            uvRow[rx] = static_cast<uint8_t>((uSum + 2u) >> 2);
            uvRow[rx + 1] = static_cast<uint8_t>((vSum + 2u) >> 2);
        }
    }
}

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

    if (cachedWidth_ != w || cachedHeight_ != h || cachedNv12_.empty()) {
        RenderNexusLogoStandbyNv12(w, h, cachedNv12_);
        cachedWidth_ = w;
        cachedHeight_ = h;
    }

    const size_t ySrcOffset = 0;
    const size_t uvSrcOffset = static_cast<size_t>(w) * h;
    if (dstStrideBytes == w) {
        std::memcpy(dst, cachedNv12_.data(), cachedNv12_.size());
    } else {
        for (uint32_t row = 0; row < h; ++row) {
            std::memcpy(
                dst + static_cast<size_t>(row) * dstStrideBytes,
                cachedNv12_.data() + ySrcOffset + static_cast<size_t>(row) * w,
                w);
        }
        uint8_t* dstUv = dst + static_cast<size_t>(dstStrideBytes) * h;
        const uint32_t uvH = h / 2;
        for (uint32_t row = 0; row < uvH; ++row) {
            std::memcpy(
                dstUv + static_cast<size_t>(row) * dstStrideBytes,
                cachedNv12_.data() + uvSrcOffset + static_cast<size_t>(row) * w,
                w);
        }
    }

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
    cachedWidth_ = 0;
    cachedHeight_ = 0;
    cachedNv12_.clear();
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

    // Smooth bilinear scale for Y plane using 16.16 fixed-point stepping (zero inner-loop division).
    const uint32_t xStep = (srcWidth > 1 && fitW > 1)
        ? static_cast<uint32_t>((static_cast<uint64_t>(srcWidth - 1) << 16) / (fitW - 1))
        : 0u;
    const uint32_t yStep = (srcHeight > 1 && fitH > 1)
        ? static_cast<uint32_t>((static_cast<uint64_t>(srcHeight - 1) << 16) / (fitH - 1))
        : 0u;
    const uint32_t maxSrcX = srcWidth - 1;
    const uint32_t maxSrcY = srcHeight - 1;

    for (uint32_t dy = 0; dy < fitH; ++dy) {
        const uint32_t yFp = dy * yStep;
        const uint32_t sy0 = std::min(yFp >> 16, maxSrcY);
        const uint32_t sy1 = sy0 < maxSrcY ? sy0 + 1 : maxSrcY;
        const uint32_t fy = (yFp >> 8) & 0xFFu;
        const uint32_t ify = 256u - fy;
        const uint8_t* sRow0 = srcY + static_cast<size_t>(sy0) * srcStrideBytes;
        const uint8_t* sRow1 = srcY + static_cast<size_t>(sy1) * srcStrideBytes;
        uint8_t* dRow = dstY + static_cast<size_t>(offsetY + dy) * dstStrideBytes + offsetX;

        uint32_t xFp = 0;
        for (uint32_t dx = 0; dx < fitW; ++dx) {
            const uint32_t sx0 = std::min(xFp >> 16, maxSrcX);
            const uint32_t sx1 = sx0 < maxSrcX ? sx0 + 1 : maxSrcX;
            const uint32_t fx = (xFp >> 8) & 0xFFu;
            const uint32_t ifx = 256u - fx;
            const uint32_t top = static_cast<uint32_t>(sRow0[sx0]) * ifx + static_cast<uint32_t>(sRow0[sx1]) * fx;
            const uint32_t bot = static_cast<uint32_t>(sRow1[sx0]) * ifx + static_cast<uint32_t>(sRow1[sx1]) * fx;
            dRow[dx] = static_cast<uint8_t>((top * ify + bot * fy + 32768u) >> 16);
            xFp += xStep;
        }
    }

    // Scale interleaved UV plane (each pair is 2 bytes).
    const uint32_t fitUvH = fitH / 2;
    const uint32_t fitUvW = fitW / 2;
    const uint32_t srcUvH = srcHeight / 2;
    const uint32_t srcUvW = srcWidth / 2;
    const uint32_t offsetUvY = offsetY / 2;
    const uint32_t offsetUvXBytes = offsetX;
    const uint32_t uvXStep = (srcUvW > 1 && fitUvW > 1)
        ? static_cast<uint32_t>((static_cast<uint64_t>(srcUvW - 1) << 16) / (fitUvW - 1))
        : 0u;
    const uint32_t uvYStep = (srcUvH > 1 && fitUvH > 1)
        ? static_cast<uint32_t>((static_cast<uint64_t>(srcUvH - 1) << 16) / (fitUvH - 1))
        : 0u;
    const uint32_t maxUvX = srcUvW > 0 ? srcUvW - 1 : 0;
    const uint32_t maxUvY = srcUvH > 0 ? srcUvH - 1 : 0;

    for (uint32_t dy = 0; dy < fitUvH; ++dy) {
        const uint32_t sy = std::min((dy * uvYStep) >> 16, maxUvY);
        const uint8_t* sRow = srcUV + static_cast<size_t>(sy) * srcStrideBytes;
        uint8_t* dRow = dstUV + static_cast<size_t>(offsetUvY + dy) * dstStrideBytes + offsetUvXBytes;
        uint32_t uvXFp = 0;
        for (uint32_t dx = 0; dx < fitUvW; ++dx) {
            const uint32_t sx = std::min(uvXFp >> 16, maxUvX);
            dRow[dx * 2] = sRow[sx * 2];
            dRow[dx * 2 + 1] = sRow[sx * 2 + 1];
            uvXFp += uvXStep;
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
