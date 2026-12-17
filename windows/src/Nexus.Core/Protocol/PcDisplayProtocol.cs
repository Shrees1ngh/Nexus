using System.Buffers.Binary;

namespace Nexus.Core.Protocol;

public static class PcDisplayProtocolConstants
{
    public const string CapabilityPcDisplayV1 = "pc.display.v1";
    public const string WebSocketDisplayPath = "/ws/display";
    public const string HeaderSession = "X-Nexus-Display-Session";
    public const string HeaderToken = "X-Nexus-Display-Token";

    public const int MaxEnvelopeBytes = 16 * 1024;
    public const int MaxWidth = 3840;
    public const int MaxHeight = 2160;
    public const int MinFps = 2;
    public const int MaxFps = 30;
}

/// <summary>
/// Binary JPEG frame framing for user-mode Windows monitor casting over /ws/display.
/// 32-byte little-endian header: Magic(4) Version(2) Flags(2) StreamGen(8) Seq(8) Width(2) Height(2) PayloadLen(4).
/// </summary>
public static class PcDisplayBinaryProtocol
{
    public const uint Magic = 0x4E584450u; // "NXDP"
    public const ushort Version = 1;
    public const int HeaderSizeBytes = 32;
    public const int MaxPayloadBytes = 2 * 1024 * 1024;

    [Flags]
    public enum FrameFlags : ushort
    {
        None = 0,
        KeyFrame = 1 << 0,
        EndOfStream = 1 << 1
    }

    public sealed record DisplayFramePacket(
        ulong StreamGeneration,
        ulong SequenceNumber,
        ushort Width,
        ushort Height,
        FrameFlags Flags,
        ReadOnlyMemory<byte> Payload);

    public static byte[] Encode(DisplayFramePacket packet)
    {
        if (packet.Payload.Length < 0 || packet.Payload.Length > MaxPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(packet), "Display frame exceeds 2 MiB.");
        }
        if (packet.Width == 0 || packet.Width > PcDisplayProtocolConstants.MaxWidth ||
            packet.Height == 0 || packet.Height > PcDisplayProtocolConstants.MaxHeight)
        {
            throw new ArgumentOutOfRangeException(nameof(packet), $"Invalid display dimensions {packet.Width}x{packet.Height}.");
        }

        var buffer = new byte[HeaderSizeBytes + packet.Payload.Length];
        var span = buffer.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span[0..4], Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..6], Version);
        BinaryPrimitives.WriteUInt16LittleEndian(span[6..8], (ushort)packet.Flags);
        BinaryPrimitives.WriteUInt64LittleEndian(span[8..16], packet.StreamGeneration);
        BinaryPrimitives.WriteUInt64LittleEndian(span[16..24], packet.SequenceNumber);
        BinaryPrimitives.WriteUInt16LittleEndian(span[24..26], packet.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(span[26..28], packet.Height);
        BinaryPrimitives.WriteUInt32LittleEndian(span[28..32], (uint)packet.Payload.Length);
        packet.Payload.Span.CopyTo(span[HeaderSizeBytes..]);
        return buffer;
    }

    public static bool TryDecode(ReadOnlySpan<byte> data, out DisplayFramePacket? packet, out string? error)
    {
        packet = null;
        error = null;

        if (data.Length < HeaderSizeBytes)
        {
            error = "Display packet shorter than header.";
            return false;
        }

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(data[0..4]);
        if (magic != Magic)
        {
            error = $"Invalid display magic 0x{magic:X8}.";
            return false;
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(data[4..6]);
        if (version != Version)
        {
            error = $"Unsupported display version {version}.";
            return false;
        }

        var flags = (FrameFlags)BinaryPrimitives.ReadUInt16LittleEndian(data[6..8]);
        var streamGen = BinaryPrimitives.ReadUInt64LittleEndian(data[8..16]);
        var seq = BinaryPrimitives.ReadUInt64LittleEndian(data[16..24]);
        var width = BinaryPrimitives.ReadUInt16LittleEndian(data[24..26]);
        var height = BinaryPrimitives.ReadUInt16LittleEndian(data[26..28]);
        var payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(data[28..32]);

        if (width == 0 || width > PcDisplayProtocolConstants.MaxWidth ||
            height == 0 || height > PcDisplayProtocolConstants.MaxHeight)
        {
            error = $"Invalid display dimensions {width}x{height}.";
            return false;
        }
        if (payloadLen > MaxPayloadBytes)
        {
            error = "Display frame payload exceeds limit.";
            return false;
        }
        if (data.Length != HeaderSizeBytes + (int)payloadLen)
        {
            error = "Display packet size mismatch.";
            return false;
        }

        var payload = data.Slice(HeaderSizeBytes, (int)payloadLen).ToArray();
        packet = new DisplayFramePacket(streamGen, seq, width, height, flags, payload);
        return true;
    }
}

public sealed record PcDisplayMonitorInfo(
    string DisplayId,
    string Label,
    int Width,
    int Height,
    bool IsPrimary);

public sealed record PcDisplaySessionRequestPayload(
    string SessionId,
    string DisplayId = "",
    int MaxWidth = 1280,
    int TargetFps = 15,
    int Quality = 72);

public sealed record PcDisplaySessionAcceptPayload(
    string SessionId,
    string Token,
    string WebSocketPath,
    string DisplayId,
    int Width,
    int Height,
    ulong StreamGeneration);

public sealed record PcDisplaySessionRejectPayload(
    string SessionId,
    string Reason,
    string? Message = null);

public sealed record PcDisplaySessionStopPayload(
    string SessionId,
    string Reason = "user_stopped");

public sealed record PcDisplayStatePayload(
    string SessionId,
    bool IsStreaming,
    string? ActiveDisplayId,
    int Width,
    int Height,
    bool CanInjectTouch,
    IReadOnlyList<PcDisplayMonitorInfo> Monitors,
    bool VirtualDriverInstalled = false);

public sealed record PcDisplayInputPayload(
    string SessionId,
    string DisplayId,
    string Action,
    double NormalizedX,
    double NormalizedY);
