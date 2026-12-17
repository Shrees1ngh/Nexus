using System.Buffers.Binary;

namespace Nexus.Core.Protocol;

public static class ScreenMirrorProtocolConstants
{
    public const string CapabilityScreenMirrorV1 = "screen.mirror.v1";
    public const string WebSocketScreenPath = "/ws/screen";
    public const string HeaderSession = "X-Nexus-Screen-Session";
    public const string HeaderToken = "X-Nexus-Screen-Token";

    public const int MaxEnvelopeBytes = 16 * 1024;
    public const int MaxWidth = 2560;
    public const int MaxHeight = 2560;
    public const int MaxFps = 60;
    public const int MinBitrateBps = 250_000;
    public const int MaxBitrateBps = 12_000_000;
}

/// <summary>
/// Binary H.264 Annex B access-unit framing over /ws/screen.
/// Exact 44-byte little-endian header layout matching NXVF so decoders share pipelines cleanly.
/// </summary>
public static class ScreenMirrorBinaryProtocol
{
    public const uint Magic = 0x4E58534Du; // "NXSM"
    public const ushort Version = 1;
    public const int HeaderSizeBytes = 44;
    public const int MaxPayloadBytes = 2 * 1024 * 1024;

    public static byte[] Encode(WebcamBinaryProtocol.FramePacket packet)
    {
        if (packet.Payload.Length < 0 || packet.Payload.Length > MaxPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(packet), "Screen frame payload exceeds 2 MiB.");
        }
        if (packet.Width == 0 || packet.Width > ScreenMirrorProtocolConstants.MaxWidth ||
            packet.Height == 0 || packet.Height > ScreenMirrorProtocolConstants.MaxHeight)
        {
            throw new ArgumentOutOfRangeException(nameof(packet), $"Invalid screen frame dimensions {packet.Width}x{packet.Height}.");
        }
        if (packet.RotationDegrees is not (0 or 90 or 180 or 270))
        {
            throw new ArgumentOutOfRangeException(nameof(packet), $"Unsupported rotation {packet.RotationDegrees}.");
        }

        var buffer = new byte[HeaderSizeBytes + packet.Payload.Length];
        var span = buffer.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span[0..4], Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..6], Version);
        BinaryPrimitives.WriteUInt16LittleEndian(span[6..8], (ushort)packet.Flags);
        BinaryPrimitives.WriteUInt64LittleEndian(span[8..16], packet.StreamGeneration);
        BinaryPrimitives.WriteUInt64LittleEndian(span[16..24], packet.SequenceNumber);
        BinaryPrimitives.WriteInt64LittleEndian(span[24..32], packet.PresentationTimeUs);
        BinaryPrimitives.WriteUInt16LittleEndian(span[32..34], packet.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(span[34..36], packet.Height);
        BinaryPrimitives.WriteUInt16LittleEndian(span[36..38], packet.RotationDegrees);
        BinaryPrimitives.WriteUInt16LittleEndian(span[38..40], packet.CodecConfigVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(span[40..44], (uint)packet.Payload.Length);
        packet.Payload.Span.CopyTo(span[HeaderSizeBytes..]);
        return buffer;
    }

    public static bool TryDecode(
        ReadOnlySpan<byte> data,
        out WebcamBinaryProtocol.FramePacket? packet,
        out string? error)
    {
        packet = null;
        error = null;

        if (data.Length < HeaderSizeBytes)
        {
            error = "Screen mirror packet shorter than header.";
            return false;
        }

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(data[0..4]);
        if (magic != Magic)
        {
            error = $"Invalid screen mirror magic 0x{magic:X8}.";
            return false;
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(data[4..6]);
        if (version != Version)
        {
            error = $"Unsupported screen mirror version {version}.";
            return false;
        }

        var flags = (WebcamBinaryProtocol.FrameFlags)BinaryPrimitives.ReadUInt16LittleEndian(data[6..8]);
        var streamGen = BinaryPrimitives.ReadUInt64LittleEndian(data[8..16]);
        var seq = BinaryPrimitives.ReadUInt64LittleEndian(data[16..24]);
        var ptsUs = BinaryPrimitives.ReadInt64LittleEndian(data[24..32]);
        var width = BinaryPrimitives.ReadUInt16LittleEndian(data[32..34]);
        var height = BinaryPrimitives.ReadUInt16LittleEndian(data[34..36]);
        var rotation = BinaryPrimitives.ReadUInt16LittleEndian(data[36..38]);
        var cfgVersion = BinaryPrimitives.ReadUInt16LittleEndian(data[38..40]);
        var payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(data[40..44]);

        if (width == 0 || width > ScreenMirrorProtocolConstants.MaxWidth ||
            height == 0 || height > ScreenMirrorProtocolConstants.MaxHeight)
        {
            error = $"Invalid screen frame dimensions {width}x{height}.";
            return false;
        }
        if (rotation is not (0 or 90 or 180 or 270))
        {
            error = $"Invalid rotation {rotation}.";
            return false;
        }
        if (payloadLen > MaxPayloadBytes)
        {
            error = $"Screen frame payload {payloadLen} exceeds max.";
            return false;
        }
        if (data.Length != HeaderSizeBytes + (int)payloadLen)
        {
            error = $"Screen packet length mismatch (expected {HeaderSizeBytes + payloadLen}, got {data.Length}).";
            return false;
        }

        var payload = data.Slice(HeaderSizeBytes, (int)payloadLen).ToArray();
        packet = new WebcamBinaryProtocol.FramePacket(
            streamGen, seq, ptsUs, width, height, rotation, cfgVersion, flags, payload);
        return true;
    }
}

public sealed record ScreenMirrorStartRequestPayload(
    string SessionId,
    int MaxLongEdge = 1280,
    int TargetFps = 30,
    int BitrateBps = 4_000_000);

public sealed record ScreenMirrorSessionAcceptPayload(
    string SessionId,
    string Token,
    string WebSocketPath,
    int Width,
    int Height,
    int Fps,
    ulong StreamGeneration,
    string Codec = "video/avc");

public sealed record ScreenMirrorSessionRejectPayload(
    string SessionId,
    string Reason,
    string? Message = null);

public sealed record ScreenMirrorSessionStopPayload(
    string SessionId,
    string Reason = "user_stopped");

public sealed record ScreenMirrorKeyframeRequestPayload(
    string SessionId,
    ulong StreamGeneration = 0);

public sealed record ScreenMirrorStatePayload(
    string SessionId,
    string State,
    int Width = 0,
    int Height = 0,
    int Fps = 0,
    ulong StreamGeneration = 0,
    string? Reason = null);
