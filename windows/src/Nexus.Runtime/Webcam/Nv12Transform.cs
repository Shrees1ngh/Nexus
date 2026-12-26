using System.Threading.Tasks;

namespace Nexus.Runtime.Webcam;

/// <summary>
/// Stride-aware NV12 pixel rotation utility preserving 4:2:0 chroma alignment.
/// All rotations are clockwise degrees required to turn the encoded buffer upright.
/// </summary>
public static class Nv12Transform
{
    public static int NormalizeRotationDegrees(int rotationDegrees)
    {
        var normalized = ((rotationDegrees % 360) + 360) % 360;
        return normalized switch
        {
            0 or 90 or 180 or 270 => normalized,
            _ => 0
        };
    }

    public static (int Width, int Height) GetRotatedDimensions(int width, int height, int rotationDegrees)
    {
        return NormalizeRotationDegrees(rotationDegrees) switch
        {
            90 or 270 => (height, width),
            _ => (width, height)
        };
    }

    /// <summary>
    /// Rotates an NV12 frame clockwise by 0, 90, 180, or 270 degrees into <paramref name="dst"/>.
    /// Produces tightly packed NV12 output (outStride == outWidth).
    /// </summary>
    public static bool RotateClockwise(
        ReadOnlySpan<byte> src,
        int srcWidth,
        int srcHeight,
        int srcStrideBytes,
        int rotationDegrees,
        Span<byte> dst,
        out int outWidth,
        out int outHeight,
        out int outStrideBytes,
        out int outPayloadBytes)
    {
        outWidth = 0;
        outHeight = 0;
        outStrideBytes = 0;
        outPayloadBytes = 0;

        if (srcWidth <= 0 || srcHeight <= 0 || (srcWidth & 1) != 0 || (srcHeight & 1) != 0) return false;
        if (srcStrideBytes < srcWidth) return false;

        var srcRequired = srcStrideBytes * srcHeight * 3 / 2;
        if (src.Length < srcRequired) return false;

        var rot = NormalizeRotationDegrees(rotationDegrees);
        (outWidth, outHeight) = GetRotatedDimensions(srcWidth, srcHeight, rot);
        outStrideBytes = outWidth;
        outPayloadBytes = outWidth * outHeight * 3 / 2;
        if (dst.Length < outPayloadBytes) return false;

        var srcUvOffset = srcStrideBytes * srcHeight;
        var dstUvOffset = outWidth * outHeight;

        var srcUvW = srcWidth / 2;
        var srcUvH = srcHeight / 2;

        switch (rot)
        {
            case 0:
            {
                if (srcStrideBytes == srcWidth)
                {
                    src[..outPayloadBytes].CopyTo(dst);
                }
                else
                {
                    for (var y = 0; y < srcHeight; y++)
                    {
                        src.Slice(y * srcStrideBytes, srcWidth).CopyTo(dst.Slice(y * srcWidth, srcWidth));
                    }
                    for (var uvRow = 0; uvRow < srcUvH; uvRow++)
                    {
                        src.Slice(srcUvOffset + uvRow * srcStrideBytes, srcWidth)
                           .CopyTo(dst.Slice(dstUvOffset + uvRow * srcWidth, srcWidth));
                    }
                }
                return true;
            }

            case 90:
            {
                // (sx, sy) -> (dx = srcHeight - 1 - sy, dy = sx)
                for (var sy = 0; sy < srcHeight; sy++)
                {
                    var sRow = sy * srcStrideBytes;
                    var dx = srcHeight - 1 - sy;
                    for (var sx = 0; sx < srcWidth; sx++)
                    {
                        dst[sx * outWidth + dx] = src[sRow + sx];
                    }
                }
                var outUvW = srcUvH;
                for (var sy = 0; sy < srcUvH; sy++)
                {
                    var sRow = srcUvOffset + sy * srcStrideBytes;
                    var dxPair = (outUvW - 1 - sy) * 2;
                    for (var sx = 0; sx < srcUvW; sx++)
                    {
                        var dIdx = dstUvOffset + sx * outWidth + dxPair;
                        var sIdx = sRow + sx * 2;
                        dst[dIdx] = src[sIdx];
                        dst[dIdx + 1] = src[sIdx + 1];
                    }
                }
                return true;
            }

            case 180:
            {
                // (sx, sy) -> (dx = srcWidth - 1 - sx, dy = srcHeight - 1 - sy)
                for (var sy = 0; sy < srcHeight; sy++)
                {
                    var sRow = sy * srcStrideBytes;
                    var dRow = (srcHeight - 1 - sy) * outWidth;
                    for (var sx = 0; sx < srcWidth; sx++)
                    {
                        dst[dRow + (srcWidth - 1 - sx)] = src[sRow + sx];
                    }
                }
                for (var sy = 0; sy < srcUvH; sy++)
                {
                    var sRow = srcUvOffset + sy * srcStrideBytes;
                    var dRow = dstUvOffset + (srcUvH - 1 - sy) * outWidth;
                    for (var sx = 0; sx < srcUvW; sx++)
                    {
                        var dIdx = dRow + (srcUvW - 1 - sx) * 2;
                        var sIdx = sRow + sx * 2;
                        dst[dIdx] = src[sIdx];
                        dst[dIdx + 1] = src[sIdx + 1];
                    }
                }
                return true;
            }

            case 270:
            {
                // (sx, sy) -> (dx = sy, dy = srcWidth - 1 - sx)
                for (var sy = 0; sy < srcHeight; sy++)
                {
                    var sRow = sy * srcStrideBytes;
                    for (var sx = 0; sx < srcWidth; sx++)
                    {
                        var dy = srcWidth - 1 - sx;
                        dst[dy * outWidth + sy] = src[sRow + sx];
                    }
                }
                for (var sy = 0; sy < srcUvH; sy++)
                {
                    var sRow = srcUvOffset + sy * srcStrideBytes;
                    var dxPair = sy * 2;
                    for (var sx = 0; sx < srcUvW; sx++)
                    {
                        var dy = srcUvW - 1 - sx;
                        var dIdx = dstUvOffset + dy * outWidth + dxPair;
                        var sIdx = sRow + sx * 2;
                        dst[dIdx] = src[sIdx];
                        dst[dIdx + 1] = src[sIdx + 1];
                    }
                }
                return true;
            }

            default:
                return false;
        }
    }

    /// <summary>
    /// Converts tightly packed NV12 to BGRA32 for WPF WriteableBitmap preview (zero allocations).
    /// </summary>
    public static bool ConvertNv12ToBgra32(
        ReadOnlySpan<byte> nv12,
        int width,
        int height,
        int strideBytes,
        Span<byte> bgraOut,
        bool mirrorHorizontal = false)
    {
        if (width <= 0 || height <= 0 || (width & 1) != 0 || (height & 1) != 0) return false;
        if (strideBytes < width) return false;
        if (nv12.Length < strideBytes * height * 3 / 2) return false;
        if (bgraOut.Length < width * height * 4) return false;

        var uvBase = strideBytes * height;
        for (var y = 0; y < height; y++)
        {
            var yRow = y * strideBytes;
            var uvRow = uvBase + (y >> 1) * strideBytes;
            var dstRow = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                var srcX = mirrorHorizontal ? (width - 1 - x) : x;
                var yVal = nv12[yRow + srcX] - 16;
                if (yVal < 0) yVal = 0;
                var uvIdx = uvRow + (srcX & ~1);
                var uVal = nv12[uvIdx] - 128;
                var vVal = nv12[uvIdx + 1] - 128;

                var c = 298 * yVal;
                var r = (c + 409 * vVal + 128) >> 8;
                var g = (c - 100 * uVal - 208 * vVal + 128) >> 8;
                var b = (c + 516 * uVal + 128) >> 8;

                var dIdx = dstRow + x * 4;
                bgraOut[dIdx] = (byte)(b < 0 ? 0 : (b > 255 ? 255 : b));
                bgraOut[dIdx + 1] = (byte)(g < 0 ? 0 : (g > 255 ? 255 : g));
                bgraOut[dIdx + 2] = (byte)(r < 0 ? 0 : (r > 255 ? 255 : r));
                bgraOut[dIdx + 3] = 255;
            }
        }
        return true;
    }

    /// <summary>
    /// Horizontally mirrors an NV12 frame in-place (optional output mirroring, off by default).
    /// </summary>
    public static void MirrorNv12InPlace(Span<byte> nv12, int width, int height, int strideBytes)
    {
        if (width <= 1 || height <= 0 || strideBytes < width) return;
        for (var y = 0; y < height; y++)
        {
            var row = y * strideBytes;
            for (var x = 0; x < width / 2; x++)
            {
                var rx = width - 1 - x;
                (nv12[row + x], nv12[row + rx]) = (nv12[row + rx], nv12[row + x]);
            }
        }
        var uvBase = strideBytes * height;
        var uvRows = height / 2;
        var uvPairs = width / 2;
        for (var y = 0; y < uvRows; y++)
        {
            var row = uvBase + y * strideBytes;
            for (var p = 0; p < uvPairs / 2; p++)
            {
                var rp = uvPairs - 1 - p;
                var i0 = row + p * 2;
                var i1 = row + rp * 2;
                (nv12[i0], nv12[i1]) = (nv12[i1], nv12[i0]);
                (nv12[i0 + 1], nv12[i1 + 1]) = (nv12[i1 + 1], nv12[i0 + 1]);
            }
        }
    }

    /// <summary>
    /// Crops and scales an NV12 frame into a landscape destination frame (Fill mode) while
    /// preserving natural aspect ratio and 4:2:0 chroma alignment (no stretching, no black bars).
    /// </summary>
    public static bool CropAndScaleFillNv12(
        ReadOnlySpan<byte> src,
        int srcWidth,
        int srcHeight,
        int srcStrideBytes,
        Span<byte> dst,
        int dstWidth,
        int dstHeight)
    {
        if (srcWidth <= 0 || srcHeight <= 0 || (srcWidth & 1) != 0 || (srcHeight & 1) != 0) return false;
        if (dstWidth <= 0 || dstHeight <= 0 || (dstWidth & 1) != 0 || (dstHeight & 1) != 0) return false;
        if (srcStrideBytes < srcWidth) return false;
        if (src.Length < srcStrideBytes * srcHeight * 3 / 2) return false;
        if (dst.Length < dstWidth * dstHeight * 3 / 2) return false;

        // Compute centered crop window matching dst aspect ratio (even coordinates for NV12).
        int cropW = srcWidth;
        int cropH = srcHeight;
        long lhs = (long)srcWidth * dstHeight;
        long rhs = (long)dstWidth * srcHeight;
        if (lhs > rhs)
        {
            cropW = (int)(((long)srcHeight * dstWidth) / dstHeight) & ~1;
            if (cropW < 2) cropW = 2;
        }
        else if (rhs > lhs)
        {
            cropH = (int)(((long)srcWidth * dstHeight) / dstWidth) & ~1;
            if (cropH < 2) cropH = 2;
        }
        int cropX = ((srcWidth - cropW) / 2) & ~1;
        int cropY = ((srcHeight - cropH) / 2) & ~1;

        var srcUvBase = srcStrideBytes * srcHeight;
        var dstUvBase = dstWidth * dstHeight;

        // Y plane — bilinear interpolation with 16.16 fixed-point stepping (zero inner-loop division).
        int maxSrcX = srcWidth - 1;
        int maxSrcY = srcHeight - 1;
        long xStep = dstWidth > 1 ? (((long)(cropW - 1) << 16) / (dstWidth - 1)) : 0;
        long yStep = dstHeight > 1 ? (((long)(cropH - 1) << 16) / (dstHeight - 1)) : 0;
        long xBaseFp = (long)cropX << 16;
        long yBaseFp = (long)cropY << 16;

        for (int dy = 0; dy < dstHeight; dy++)
        {
            long yFp = yBaseFp + dy * yStep;
            int sy0 = (int)(yFp >> 16);
            int fy = (int)((yFp >> 8) & 0xFF);
            int ify = 256 - fy;
            if (sy0 > maxSrcY) sy0 = maxSrcY;
            int sy1 = sy0 < maxSrcY ? sy0 + 1 : maxSrcY;
            int sRow0 = sy0 * srcStrideBytes;
            int sRow1 = sy1 * srcStrideBytes;
            int dRow = dy * dstWidth;

            long xFp = xBaseFp;
            for (int dx = 0; dx < dstWidth; dx++)
            {
                int sx0 = (int)(xFp >> 16);
                int fx = (int)((xFp >> 8) & 0xFF);
                int ifx = 256 - fx;
                if (sx0 > maxSrcX) sx0 = maxSrcX;
                int sx1 = sx0 < maxSrcX ? sx0 + 1 : maxSrcX;

                int p00 = src[sRow0 + sx0];
                int p10 = src[sRow0 + sx1];
                int p01 = src[sRow1 + sx0];
                int p11 = src[sRow1 + sx1];
                int top = p00 * ifx + p10 * fx;
                int bot = p01 * ifx + p11 * fx;
                dst[dRow + dx] = (byte)((top * ify + bot * fy + 32768) >> 16);
                xFp += xStep;
            }
        }

        // Interleaved UV plane (16.16 fixed-point stepping, zero inner-loop division).
        int dstUvH = dstHeight / 2;
        int dstUvW = dstWidth / 2;
        int cropUvH = cropH / 2;
        int cropUvW = cropW / 2;
        int cropUvX = cropX;
        int cropUvY = cropY / 2;
        long uvXStep = dstUvW > 1 ? (((long)(cropUvW - 1) << 16) / (dstUvW - 1)) : 0;
        long uvYStep = dstUvH > 1 ? (((long)(cropUvH - 1) << 16) / (dstUvH - 1)) : 0;
        int maxSrcUvX = srcWidth / 2 - 1;
        int maxSrcUvY = srcHeight / 2 - 1;

        for (int dy = 0; dy < dstUvH; dy++)
        {
            int sy = cropUvY + (int)((dy * uvYStep) >> 16);
            if (sy > maxSrcUvY) sy = maxSrcUvY;
            int sRow = srcUvBase + sy * srcStrideBytes + cropUvX;
            int dRow = dstUvBase + dy * dstWidth;
            long uvXFp = 0;
            for (int dx = 0; dx < dstUvW; dx++)
            {
                int sx = (int)(uvXFp >> 16);
                if (sx > maxSrcUvX) sx = maxSrcUvX;
                int sxPair = sx * 2;
                dst[dRow + dx * 2] = src[sRow + sxPair];
                dst[dRow + dx * 2 + 1] = src[sRow + sxPair + 1];
                uvXFp += uvXStep;
            }
        }
        return true;
    }

    /// <summary>
    /// Fast multi-threaded cache-tiled rotation for array-backed NV12 buffers.
    /// Avoids cache thrashing at 1080p30 while keeping exact 4:2:0 chroma alignment.
    /// </summary>
    public static bool RotateClockwise(
        byte[] src,
        int srcWidth,
        int srcHeight,
        int srcStrideBytes,
        int rotationDegrees,
        byte[] dst,
        out int outWidth,
        out int outHeight,
        out int outStrideBytes,
        out int outPayloadBytes)
    {
        outWidth = 0;
        outHeight = 0;
        outStrideBytes = 0;
        outPayloadBytes = 0;

        if (srcWidth <= 0 || srcHeight <= 0 || (srcWidth & 1) != 0 || (srcHeight & 1) != 0) return false;
        if (srcStrideBytes < srcWidth) return false;
        var srcRequired = srcStrideBytes * srcHeight * 3 / 2;
        if (src.Length < srcRequired) return false;

        var rot = NormalizeRotationDegrees(rotationDegrees);
        (outWidth, outHeight) = GetRotatedDimensions(srcWidth, srcHeight, rot);
        outStrideBytes = outWidth;
        outPayloadBytes = outWidth * outHeight * 3 / 2;
        if (dst.Length < outPayloadBytes) return false;

        if (rot == 0)
        {
            return RotateClockwise(src.AsSpan(0, srcRequired), srcWidth, srcHeight, srcStrideBytes, 0, dst, out outWidth, out outHeight, out outStrideBytes, out outPayloadBytes);
        }

        var srcUvOffset = srcStrideBytes * srcHeight;
        var dstUvOffset = outWidth * outHeight;
        var srcUvW = srcWidth / 2;
        var srcUvH = srcHeight / 2;
        int ow = outWidth;
        const int Tile = 32;

        switch (rot)
        {
            case 90:
            {
                int tilesY = (srcHeight + Tile - 1) / Tile;
                Parallel.For(0, tilesY, ty =>
                {
                    int syStart = ty * Tile;
                    int syEnd = Math.Min(syStart + Tile, srcHeight);
                    for (int sxStart = 0; sxStart < srcWidth; sxStart += Tile)
                    {
                        int sxEnd = Math.Min(sxStart + Tile, srcWidth);
                        for (int sy = syStart; sy < syEnd; sy++)
                        {
                            int sRow = sy * srcStrideBytes;
                            int dx = srcHeight - 1 - sy;
                            for (int sx = sxStart; sx < sxEnd; sx++)
                            {
                                dst[sx * ow + dx] = src[sRow + sx];
                            }
                        }
                    }
                });
                int uvTilesY = (srcUvH + Tile - 1) / Tile;
                Parallel.For(0, uvTilesY, ty =>
                {
                    int syStart = ty * Tile;
                    int syEnd = Math.Min(syStart + Tile, srcUvH);
                    for (int sxStart = 0; sxStart < srcUvW; sxStart += Tile)
                    {
                        int sxEnd = Math.Min(sxStart + Tile, srcUvW);
                        for (int sy = syStart; sy < syEnd; sy++)
                        {
                            int sRow = srcUvOffset + sy * srcStrideBytes;
                            int dxPair = (srcUvH - 1 - sy) * 2;
                            for (int sx = sxStart; sx < sxEnd; sx++)
                            {
                                int dIdx = dstUvOffset + sx * ow + dxPair;
                                int sIdx = sRow + sx * 2;
                                dst[dIdx] = src[sIdx];
                                dst[dIdx + 1] = src[sIdx + 1];
                            }
                        }
                    }
                });
                return true;
            }
            case 180:
            {
                Parallel.For(0, srcHeight, sy =>
                {
                    int sRow = sy * srcStrideBytes;
                    int dRow = (srcHeight - 1 - sy) * ow;
                    for (int sx = 0; sx < srcWidth; sx++)
                    {
                        dst[dRow + (srcWidth - 1 - sx)] = src[sRow + sx];
                    }
                });
                Parallel.For(0, srcUvH, sy =>
                {
                    int sRow = srcUvOffset + sy * srcStrideBytes;
                    int dRow = dstUvOffset + (srcUvH - 1 - sy) * ow;
                    for (int sx = 0; sx < srcUvW; sx++)
                    {
                        int dIdx = dRow + (srcUvW - 1 - sx) * 2;
                        int sIdx = sRow + sx * 2;
                        dst[dIdx] = src[sIdx];
                        dst[dIdx + 1] = src[sIdx + 1];
                    }
                });
                return true;
            }
            case 270:
            {
                int tilesY = (srcHeight + Tile - 1) / Tile;
                Parallel.For(0, tilesY, ty =>
                {
                    int syStart = ty * Tile;
                    int syEnd = Math.Min(syStart + Tile, srcHeight);
                    for (int sxStart = 0; sxStart < srcWidth; sxStart += Tile)
                    {
                        int sxEnd = Math.Min(sxStart + Tile, srcWidth);
                        for (int sy = syStart; sy < syEnd; sy++)
                        {
                            int sRow = sy * srcStrideBytes;
                            for (int sx = sxStart; sx < sxEnd; sx++)
                            {
                                dst[(srcWidth - 1 - sx) * ow + sy] = src[sRow + sx];
                            }
                        }
                    }
                });
                int uvTilesY = (srcUvH + Tile - 1) / Tile;
                Parallel.For(0, uvTilesY, ty =>
                {
                    int syStart = ty * Tile;
                    int syEnd = Math.Min(syStart + Tile, srcUvH);
                    for (int sxStart = 0; sxStart < srcUvW; sxStart += Tile)
                    {
                        int sxEnd = Math.Min(sxStart + Tile, srcUvW);
                        for (int sy = syStart; sy < syEnd; sy++)
                        {
                            int sRow = srcUvOffset + sy * srcStrideBytes;
                            int dxPair = sy * 2;
                            for (int sx = sxStart; sx < sxEnd; sx++)
                            {
                                int dIdx = dstUvOffset + (srcUvW - 1 - sx) * ow + dxPair;
                                int sIdx = sRow + sx * 2;
                                dst[dIdx] = src[sIdx];
                                dst[dIdx + 1] = src[sIdx + 1];
                            }
                        }
                    }
                });
                return true;
            }
            default:
                return false;
        }
    }

    /// <summary>
    /// Fast multi-threaded crop-and-scale Fill for array-backed NV12 buffers.
    /// </summary>
    public static bool CropAndScaleFillNv12(
        byte[] src,
        int srcWidth,
        int srcHeight,
        int srcStrideBytes,
        byte[] dst,
        int dstWidth,
        int dstHeight)
    {
        if (srcWidth <= 0 || srcHeight <= 0 || (srcWidth & 1) != 0 || (srcHeight & 1) != 0) return false;
        if (dstWidth <= 0 || dstHeight <= 0 || (dstWidth & 1) != 0 || (dstHeight & 1) != 0) return false;
        if (srcStrideBytes < srcWidth) return false;
        if (src.Length < srcStrideBytes * srcHeight * 3 / 2) return false;
        if (dst.Length < dstWidth * dstHeight * 3 / 2) return false;

        int cropW = srcWidth;
        int cropH = srcHeight;
        long lhs = (long)srcWidth * dstHeight;
        long rhs = (long)dstWidth * srcHeight;
        if (lhs > rhs)
        {
            cropW = (int)(((long)srcHeight * dstWidth) / dstHeight) & ~1;
            if (cropW < 2) cropW = 2;
        }
        else if (rhs > lhs)
        {
            cropH = (int)(((long)srcWidth * dstHeight) / dstWidth) & ~1;
            if (cropH < 2) cropH = 2;
        }
        int cropX = ((srcWidth - cropW) / 2) & ~1;
        int cropY = ((srcHeight - cropH) / 2) & ~1;

        var srcUvBase = srcStrideBytes * srcHeight;
        var dstUvBase = dstWidth * dstHeight;
        int maxSrcX = srcWidth - 1;
        int maxSrcY = srcHeight - 1;
        long xStep = dstWidth > 1 ? (((long)(cropW - 1) << 16) / (dstWidth - 1)) : 0;
        long yStep = dstHeight > 1 ? (((long)(cropH - 1) << 16) / (dstHeight - 1)) : 0;
        long xBaseFp = (long)cropX << 16;
        long yBaseFp = (long)cropY << 16;

        Parallel.For(0, dstHeight, dy =>
        {
            long yFp = yBaseFp + dy * yStep;
            int sy0 = (int)(yFp >> 16);
            int fy = (int)((yFp >> 8) & 0xFF);
            int ify = 256 - fy;
            if (sy0 > maxSrcY) sy0 = maxSrcY;
            int sy1 = sy0 < maxSrcY ? sy0 + 1 : maxSrcY;
            int sRow0 = sy0 * srcStrideBytes;
            int sRow1 = sy1 * srcStrideBytes;
            int dRow = dy * dstWidth;

            long xFp = xBaseFp;
            for (int dx = 0; dx < dstWidth; dx++)
            {
                int sx0 = (int)(xFp >> 16);
                int fx = (int)((xFp >> 8) & 0xFF);
                int ifx = 256 - fx;
                if (sx0 > maxSrcX) sx0 = maxSrcX;
                int sx1 = sx0 < maxSrcX ? sx0 + 1 : maxSrcX;

                int p00 = src[sRow0 + sx0];
                int p10 = src[sRow0 + sx1];
                int p01 = src[sRow1 + sx0];
                int p11 = src[sRow1 + sx1];
                int top = p00 * ifx + p10 * fx;
                int bot = p01 * ifx + p11 * fx;
                dst[dRow + dx] = (byte)((top * ify + bot * fy + 32768) >> 16);
                xFp += xStep;
            }
        });

        int dstUvH = dstHeight / 2;
        int dstUvW = dstWidth / 2;
        int cropUvH = cropH / 2;
        int cropUvW = cropW / 2;
        int cropUvX = cropX;
        int cropUvY = cropY / 2;
        long uvXStep = dstUvW > 1 ? (((long)(cropUvW - 1) << 16) / (dstUvW - 1)) : 0;
        long uvYStep = dstUvH > 1 ? (((long)(cropUvH - 1) << 16) / (dstUvH - 1)) : 0;
        int maxSrcUvX = srcWidth / 2 - 1;
        int maxSrcUvY = srcHeight / 2 - 1;

        Parallel.For(0, dstUvH, dy =>
        {
            int sy = cropUvY + (int)((dy * uvYStep) >> 16);
            if (sy > maxSrcUvY) sy = maxSrcUvY;
            int sRow = srcUvBase + sy * srcStrideBytes + cropUvX;
            int dRow = dstUvBase + dy * dstWidth;
            long uvXFp = 0;
            for (int dx = 0; dx < dstUvW; dx++)
            {
                int sx = (int)(uvXFp >> 16);
                if (sx > maxSrcUvX) sx = maxSrcUvX;
                int sxPair = sx * 2;
                dst[dRow + dx * 2] = src[sRow + sxPair];
                dst[dRow + dx * 2 + 1] = src[sRow + sxPair + 1];
                uvXFp += uvXStep;
            }
        });
        return true;
    }
}
