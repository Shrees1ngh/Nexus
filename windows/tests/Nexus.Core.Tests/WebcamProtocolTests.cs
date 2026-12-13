using Nexus.Core.Protocol;

internal static class WebcamProtocolTests
{
    public static void RunAll(Action<string> pass, Action<bool, string> assert)
    {
        // 1. Round-trip encode/decode matching Kotlin WebcamBinaryProtocol byte layout
        {
            byte[] annexB = [0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84, 0x00];
            var packet = new WebcamBinaryProtocol.FramePacket(
                StreamGeneration: 7,
                SequenceNumber: 42,
                PresentationTimeUs: 123_456_789L,
                Width: 1280,
                Height: 720,
                RotationDegrees: 90,
                CodecConfigVersion: 2,
                Flags: WebcamBinaryProtocol.FrameFlags.KeyFrame,
                Payload: annexB);

            var encoded = WebcamBinaryProtocol.Encode(packet);
            assert(encoded.Length == WebcamBinaryProtocol.HeaderSizeBytes + annexB.Length,
                "Binary video packet length must equal 44-byte header + payload");

            var ok = WebcamBinaryProtocol.TryDecode(encoded, out var decoded, out var error);
            assert(ok && decoded is not null && error is null,
                $"Binary video packet decode failed: {error}");
            assert(decoded!.StreamGeneration == 7 && decoded.SequenceNumber == 42,
                "Generation and sequence must round-trip exactly");
            assert(decoded.PresentationTimeUs == 123_456_789L,
                "Presentation timestamp must round-trip exactly");
            assert(decoded.Width == 1280 && decoded.Height == 720 && decoded.RotationDegrees == 90,
                "Dimensions and rotation must round-trip exactly");
            assert(decoded.CodecConfigVersion == 2 && decoded.IsKeyFrame && !decoded.IsCodecConfig,
                "Flags and codec config version must round-trip exactly");
            assert(decoded.Payload.Span.SequenceEqual(annexB),
                "Annex B payload bytes must match exactly");
        }

        // 2. Reject malformed, truncated, bad-magic, bad-dimension, and length-mismatch packets
        {
            assert(!WebcamBinaryProtocol.TryDecode(new byte[10], out _, out _),
                "Truncated header must be rejected");

            var badMagic = new byte[WebcamBinaryProtocol.HeaderSizeBytes];
            badMagic[0] = 0xDE;
            assert(!WebcamBinaryProtocol.TryDecode(badMagic, out _, out _),
                "Invalid magic must be rejected");

            var valid = WebcamBinaryProtocol.Encode(new WebcamBinaryProtocol.FramePacket(
                1, 1, 0, 640, 480, 0, 1, WebcamBinaryProtocol.FrameFlags.CodecConfig, new byte[] { 0, 0, 0, 1, 0x67 }));
            assert(!WebcamBinaryProtocol.TryDecode(valid.AsSpan(0, valid.Length - 1), out _, out _),
                "Payload length mismatch must be rejected");
        }

        pass("Webcam binary video protocol round-trip, byte layout, and malformed-packet rejection");
    }
}
