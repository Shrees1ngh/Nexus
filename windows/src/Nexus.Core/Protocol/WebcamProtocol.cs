using System.Buffers.Binary;

namespace Nexus.Core.Protocol;

/// <summary>
/// Compact binary framing protocol for H.264/AVC Annex B video access units sent over
/// the dedicated authenticated binary WSS endpoint (/ws/webcam).
/// All integer fields are little-endian.
/// </summary>
public static class WebcamBinaryProtocol
{
    public const uint Magic = 0x4E585646u; // "NXVF"
    public const ushort Version = 1;
    public const int HeaderSizeBytes = 44;
    public const int MaxPayloadBytes = 2 * 1024 * 1024; // 2 MiB max single access unit
    public const int MaxWidth = 1920;
    public const int MaxHeight = 1080;

    [Flags]
    public enum FrameFlags : ushort
    {
        None = 0,
        KeyFrame = 1 << 0,
        CodecConfig = 1 << 1,
        EndOfStream = 1 << 2
    }

    public sealed record FramePacket(
        ulong StreamGeneration,
        ulong SequenceNumber,
        long PresentationTimeUs,
        ushort Width,
        ushort Height,
        ushort RotationDegrees,
        ushort CodecConfigVersion,
        FrameFlags Flags,
        ReadOnlyMemory<byte> Payload)
    {
        public bool IsKeyFrame => (Flags & FrameFlags.KeyFrame) != 0;
        public bool IsCodecConfig => (Flags & FrameFlags.CodecConfig) != 0;
        public bool IsEndOfStream => (Flags & FrameFlags.EndOfStream) != 0;
    }

    public static byte[] Encode(FramePacket packet)
    {
        if (packet.Payload.Length < 0 || packet.Payload.Length > MaxPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(packet), $"Payload length {packet.Payload.Length} exceeds limit {MaxPayloadBytes}.");
        }
        if (packet.Width == 0 || packet.Width > MaxWidth || packet.Height == 0 || packet.Height > MaxHeight)
        {
            throw new ArgumentOutOfRangeException(nameof(packet), $"Invalid frame dimensions {packet.Width}x{packet.Height}.");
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

    public static bool TryDecode(ReadOnlySpan<byte> data, out FramePacket? packet, out string? error)
    {
        packet = null;
        error = null;

        if (data.Length < HeaderSizeBytes)
        {
            error = "Frame packet shorter than header size.";
            return false;
        }

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(data[0..4]);
        if (magic != Magic)
        {
            error = $"Invalid frame magic 0x{magic:X8}.";
            return false;
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(data[4..6]);
        if (version != Version)
        {
            error = $"Unsupported frame protocol version {version}.";
            return false;
        }

        var flags = (FrameFlags)BinaryPrimitives.ReadUInt16LittleEndian(data[6..8]);
        var streamGen = BinaryPrimitives.ReadUInt64LittleEndian(data[8..16]);
        var seq = BinaryPrimitives.ReadUInt64LittleEndian(data[16..24]);
        var ptsUs = BinaryPrimitives.ReadInt64LittleEndian(data[24..32]);
        var width = BinaryPrimitives.ReadUInt16LittleEndian(data[32..34]);
        var height = BinaryPrimitives.ReadUInt16LittleEndian(data[34..36]);
        var rotation = BinaryPrimitives.ReadUInt16LittleEndian(data[36..38]);
        var cfgVersion = BinaryPrimitives.ReadUInt16LittleEndian(data[38..40]);
        var payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(data[40..44]);

        if (width == 0 || width > MaxWidth || height == 0 || height > MaxHeight)
        {
            error = $"Invalid frame dimensions {width}x{height}.";
            return false;
        }
        if (rotation is not (0 or 90 or 180 or 270))
        {
            error = $"Invalid rotation degrees {rotation}.";
            return false;
        }
        if (payloadLen > MaxPayloadBytes)
        {
            error = $"Payload length {payloadLen} exceeds maximum {MaxPayloadBytes}.";
            return false;
        }
        if (data.Length != HeaderSizeBytes + (int)payloadLen)
        {
            error = $"Packet size mismatch (expected {HeaderSizeBytes + payloadLen}, got {data.Length}).";
            return false;
        }

        var payload = data.Slice(HeaderSizeBytes, (int)payloadLen).ToArray();
        packet = new FramePacket(
            streamGen,
            seq,
            ptsUs,
            width,
            height,
            rotation,
            cfgVersion,
            flags,
            payload);
        return true;
    }
}

/// <summary>
/// Control-plane message types and capability identifier for webcam session authorization.
/// </summary>
public static class WebcamProtocolConstants
{
    public const string CapabilityWebcamV1 = "webcam.v1";
    public const string WebSocketVideoPath = "/ws/webcam";

    public const string SessionRequest = "webcam.session.request";
    public const string SessionAccept = "webcam.session.accept";
    public const string SessionReject = "webcam.session.reject";
    public const string SessionStop = "webcam.session.stop";
    public const string KeyframeRequest = "webcam.keyframe.request";
    public const string SessionError = "webcam.session.error";

    // Desktop-initiated start approval & session-scoped remote camera controls
    public const string StartRequest = "webcam.start.request";
    public const string StartReject = "webcam.start.reject";
    public const string RemoteCommand = "webcam.command";
    public const string RemoteCommandAck = "webcam.command.ack";
    public const string RemoteState = "webcam.state";

    public const string CmdSwitchCamera = "switch_camera";
    public const string CmdSetQuality = "set_quality";
    public const string CmdSetZoom = "set_zoom";
    public const string CmdSetFlashlight = "set_flashlight";
    public const string CmdSetFocusMode = "set_focus_mode";
    public const string CmdTriggerFocus = "trigger_focus";
    public const string CmdPause = "pause";
    public const string CmdResume = "resume";
    public const string CmdStop = "stop";

    public static bool IsSupportedRemoteCommand(string? command) => command is
        CmdSwitchCamera or CmdSetQuality or CmdSetZoom or CmdSetFlashlight or
        CmdSetFocusMode or CmdTriggerFocus or CmdPause or CmdResume or CmdStop;
}

public sealed record WebcamRemoteState(
    string? SessionId = null,
    ulong StreamGeneration = 0,
    string State = "idle",
    string Facing = "back",
    string Preset = "balanced",
    int Width = 0,
    int Height = 0,
    int Fps = 0,
    string EncoderName = "",
    double Zoom = 1.0,
    double MinZoom = 1.0,
    double MaxZoom = 1.0,
    bool FlashSupported = false,
    bool FlashEnabled = false,
    bool FocusSupported = false,
    string FocusMode = "continuous",
    bool Paused = false);

public sealed record WebcamCommandAck(
    string SessionId,
    string CommandId,
    ulong StreamGeneration,
    string Command,
    bool Ok,
    string? AppliedValue = null,
    string? Error = null);
