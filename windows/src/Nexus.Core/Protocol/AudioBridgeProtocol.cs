using System.Buffers.Binary;

namespace Nexus.Core.Protocol;

public static class AudioBridgeProtocolConstants
{
    public const string WebSocketAudioPath = "/ws/audio";
    public const string SessionHeader = "X-Nexus-Audio-Session";
    public const string TokenHeader = "X-Nexus-Audio-Token";

    public const uint FrameMagic = 0x4E584155; // "NXAU"
    public const byte ProtocolVersion = 1;
    public const int HeaderSize = 16;

    public const byte DirectionPcToPhone = 1; // Phone as speaker
    public const byte DirectionPhoneToPc = 2; // Phone sound on PC
    public const byte DirectionMicToPc = 3;   // Phone microphone on PC

    public const int SampleRate = 48_000;
    public const int Channels = 2;
    public const int BitsPerSample = 16;
    public const int FrameDurationMs = 20;
    public const int PcmBytesPerFrame = SampleRate * Channels * (BitsPerSample / 8) * FrameDurationMs / 1000; // 3840
    public const int MaxPayloadBytes = 65_536;

    public const string ModePcToPhone = "pc_to_phone";
    public const string ModePhoneToPc = "phone_to_pc";
    public const string ModeMicToPc = "mic_to_pc";

    public const string MsgSessionRequest = "audio.session.request";
    public const string MsgSessionAccept = "audio.session.accept";
    public const string MsgSessionStop = "audio.session.stop";
    public const string MsgState = "audio.state";
    public const string MsgClientRequest = "audio.client.request";

    public static bool IsSupportedMode(string? mode) =>
        mode is ModePcToPhone or ModePhoneToPc or ModeMicToPc;
}

public readonly record struct AudioFrameHeader(
    byte Version,
    byte Direction,
    ushort SampleRateDiv100,
    byte Channels,
    byte Flags,
    uint Sequence,
    int PayloadBytes)
{
    public int SampleRate => SampleRateDiv100 * 100;
}

public static class AudioBridgeCodec
{
    public static int WritePacket(
        Span<byte> destination,
        byte direction,
        uint sequence,
        ReadOnlySpan<byte> pcmPayload,
        int sampleRate = AudioBridgeProtocolConstants.SampleRate,
        byte channels = AudioBridgeProtocolConstants.Channels)
    {
        if (destination.Length < AudioBridgeProtocolConstants.HeaderSize + pcmPayload.Length)
            throw new ArgumentException("Destination buffer too small.", nameof(destination));

        BinaryPrimitives.WriteUInt32LittleEndian(destination[0..4], AudioBridgeProtocolConstants.FrameMagic);
        destination[4] = AudioBridgeProtocolConstants.ProtocolVersion;
        destination[5] = direction;
        BinaryPrimitives.WriteUInt16LittleEndian(destination[6..8], (ushort)(sampleRate / 100));
        destination[8] = channels;
        destination[9] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(destination[10..12], (ushort)pcmPayload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..16], sequence);
        pcmPayload.CopyTo(destination[AudioBridgeProtocolConstants.HeaderSize..]);
        return AudioBridgeProtocolConstants.HeaderSize + pcmPayload.Length;
    }

    public static bool TryParsePacket(ReadOnlySpan<byte> data, out AudioFrameHeader header, out ReadOnlySpan<byte> payload)
    {
        header = default;
        payload = default;
        if (data.Length < AudioBridgeProtocolConstants.HeaderSize) return false;

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(data[0..4]);
        if (magic != AudioBridgeProtocolConstants.FrameMagic) return false;

        var version = data[4];
        if (version != AudioBridgeProtocolConstants.ProtocolVersion) return false;

        var direction = data[5];
        var sampleRateDiv100 = BinaryPrimitives.ReadUInt16LittleEndian(data[6..8]);
        var channels = data[8];
        var flags = data[9];
        var payloadBytes = (int)BinaryPrimitives.ReadUInt16LittleEndian(data[10..12]);
        var sequence = BinaryPrimitives.ReadUInt32LittleEndian(data[12..16]);

        if (payloadBytes <= 0 ||
            payloadBytes > AudioBridgeProtocolConstants.MaxPayloadBytes ||
            data.Length < AudioBridgeProtocolConstants.HeaderSize + payloadBytes)
        {
            return false;
        }

        header = new AudioFrameHeader(version, direction, sampleRateDiv100, channels, flags, sequence, payloadBytes);
        payload = data.Slice(AudioBridgeProtocolConstants.HeaderSize, payloadBytes);
        return true;
    }
}
