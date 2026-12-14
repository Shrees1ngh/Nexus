using System.IO.Compression;
using System.Text.Json;
using Nexus.Core.Protocol;

internal static class MediaControlsProtocolTests
{
    public static void RunAll(Action<string, Action> runTest, Action<bool, string> assert)
    {
        runTest("media.controls.v1 serialization parity, 8-session cap, and closed enums", () =>
        {
            var session = new MediaSessionItem(
                SessionKey: "ms-1",
                PackageName: "com.spotify.music",
                AppName: "Spotify",
                PlaybackState: MediaPlaybackStates.Playing,
                Title: "Midnight City",
                Artist: "M83",
                Album: "Hurry Up, We're Dreaming",
                PositionMs: 42_500,
                DurationMs: 243_000,
                PlaybackSpeed: 1.0,
                PositionUpdatedAtUtc: "2026-12-12T10:00:00.000Z",
                ArtworkHash: new string('a', 64),
                SupportedCommands:
                [
                    MediaCommands.Play,
                    MediaCommands.Pause,
                    MediaCommands.TogglePlayPause,
                    MediaCommands.Next,
                    MediaCommands.Previous,
                    MediaCommands.SeekTo,
                    MediaCommands.SeekForward,
                    MediaCommands.SeekBackward
                ]);

            var state = new MediaStatePayload(
                SequenceNumber: 1,
                CapturedAtUtc: "2026-12-12T10:00:00.000Z",
                ActiveSessionKey: "ms-1",
                Truncated: false,
                Sessions: [session]);

            var env = new ProtocolEnvelope(
                V: 1,
                Type: MessageTypes.MediaState,
                Id: "mc-env-1",
                TimestampUtc: DateTimeOffset.Parse("2026-12-12T10:00:00.000Z"),
                Payload: JsonSerializer.SerializeToElement(state, ProtocolJson.Options));

            var packed = ProtocolEnvelopeSerializer.SerializeAndValidate(env);
            assert(packed.IsValid && packed.RawJson is not null, "media.state must serialize cleanly");
            assert(packed.RawJson!.Contains("\"sessionKey\":\"ms-1\"", StringComparison.Ordinal), "Expected camelCase sessionKey");

            var parsed = JsonSerializer.Deserialize<ProtocolEnvelope>(packed.RawJson, ProtocolJson.Options)!
                .Payload!.Value.Deserialize<MediaStatePayload>(ProtocolJson.Options);
            assert(MediaControlsProtocolValidator.ValidateState(parsed, packed.Utf8ByteCount).IsValid, "Round-tripped media.state must validate");

            // 9 sessions violates 8-session cap
            var tooMany = Enumerable.Range(1, 9)
                .Select(i => session with { SessionKey = $"ms-{i}" })
                .ToList();
            assert(!MediaControlsProtocolValidator.ValidateState(state with { Sessions = tooMany }).IsValid,
                "9 sessions must fail 8-session cap validation");

            // Control characters and non-UTC timestamps rejected
            assert(!MediaControlsProtocolValidator.ValidateState(state with { CapturedAtUtc = "2026-12-12T10:00:00+05:30" }).IsValid,
                "Non-UTC capturedAtUtc must be rejected");
            assert(!MediaControlsProtocolValidator.ValidateState(state with { Sessions = [session with { Title = "Bad\u0007Title" }] }).IsValid,
                "Control characters in metadata must be rejected");
        });

        runTest("media.status precedence separates sharing_paused from player playback paused", () =>
        {
            var pausedSharing = new MediaStatusPayload(
                SequenceNumber: 2,
                CapturedAtUtc: "2026-12-12T10:01:00.000Z",
                SharingStatus: MediaSharingStatuses.SharingPaused,
                PermissionGranted: true,
                ListenerBound: true,
                SharingEnabled: true,
                SharingPaused: true,
                MetadataRedacted: false,
                Reason: MediaSharingStatusReasons.SessionChanged);
            assert(MediaControlsProtocolValidator.ValidateStatus(pausedSharing).IsValid,
                "sharing_paused status with sharingPaused=true must validate");

            var invalidBoundNoPerm = pausedSharing with
            {
                SharingStatus = MediaSharingStatuses.PermissionDenied,
                PermissionGranted = false,
                ListenerBound = true
            };
            assert(!MediaControlsProtocolValidator.ValidateStatus(invalidBoundNoPerm).IsValid,
                "listenerBound=true when permissionGranted=false must be rejected");

            var mismatch = pausedSharing with { SharingStatus = MediaSharingStatuses.Enabled };
            assert(!MediaControlsProtocolValidator.ValidateStatus(mismatch).IsValid,
                "SharingStatus mismatching precedence order must fail");
        });

        runTest("media.command rejects select_session and validates seek parameters", () =>
        {
            assert(!MediaControlsProtocolValidator.ValidateCommand(
                new MediaCommandPayload("ms-1", "select_session"), "cmd-1").IsValid,
                "select_session must not be allowed as a remote wire command");

            assert(MediaControlsProtocolValidator.ValidateCommand(
                new MediaCommandPayload("ms-1", MediaCommands.SeekTo, PositionMs: 12000), "cmd-2").IsValid,
                "seek_to with positionMs must validate");

            assert(!MediaControlsProtocolValidator.ValidateCommand(
                new MediaCommandPayload("ms-1", MediaCommands.SeekTo, PositionMs: 12000, DeltaMs: 10000), "cmd-3").IsValid,
                "seek_to with deltaMs set must fail");

            assert(MediaControlsProtocolValidator.ValidateCommand(
                new MediaCommandPayload("ms-1", MediaCommands.SeekForward, DeltaMs: 10000), "cmd-4").IsValid,
                "seek_forward with valid deltaMs must validate");

            assert(!MediaControlsProtocolValidator.ValidateCommand(
                new MediaCommandPayload("ms-1", MediaCommands.SeekBackward, DeltaMs: 500), "cmd-5").IsValid,
                "seek_backward with deltaMs < 1000ms must fail");

            assert(!MediaControlsProtocolValidator.ValidateCommand(
                new MediaCommandPayload("ms-1", MediaCommands.Play, PositionMs: 1000), "cmd-6").IsValid,
                "play must reject non-null positionMs");
        });

        runTest("media.artwork validates 64-hex SHA-256 of encoded bytes and rejects spoofed or bomb headers", () =>
        {
            var validPng = CreateSolidPngBytes(24, 24);
            var hash = MediaControlsProtocolValidator.ComputeEncodedArtworkSha256Hex(validPng);
            assert(MediaControlsProtocolValidator.IsValidLowercaseSha256Hex(hash), "Hash must be 64 lowercase hex");

            var art = new MediaArtworkPayload(
                SequenceNumber: 5,
                CapturedAtUtc: "2026-12-12T10:02:00.000Z",
                SessionKey: "ms-1",
                ArtworkHash: hash,
                MimeType: MediaArtworkMimeTypes.Png,
                Width: 24,
                Height: 24,
                DataBase64: Convert.ToBase64String(validPng));

            assert(MediaControlsProtocolValidator.ValidateArtwork(art, out var decoded).IsValid && decoded is not null,
                "Valid PNG artwork with matching encoded SHA-256 and header dims must pass");

            // Uppercase / wrong hash rejected
            assert(!MediaControlsProtocolValidator.ValidateArtwork(art with { ArtworkHash = hash.ToUpperInvariant() }, out _).IsValid,
                "Uppercase artworkHash must be rejected");
            assert(!MediaControlsProtocolValidator.ValidateArtwork(art with { ArtworkHash = new string('b', 64) }, out _).IsValid,
                "Mismatched SHA-256 over encoded bytes must be rejected");

            // Dimension mismatch vs container IHDR header rejected
            assert(!MediaControlsProtocolValidator.ValidateArtwork(art with { Width = 32, Height = 32 }, out _).IsValid,
                "Declared dimensions differing from actual PNG header must be rejected");

            // Bomb header >256 px rejected before bitmap decode
            var bombPng = CreateSolidPngBytes(300, 300);
            var bombHash = MediaControlsProtocolValidator.ComputeEncodedArtworkSha256Hex(bombPng);
            var bombArt = art with
            {
                ArtworkHash = bombHash,
                Width = 300,
                Height = 300,
                DataBase64 = Convert.ToBase64String(bombPng)
            };
            assert(!MediaControlsProtocolValidator.ValidateArtwork(bombArt, out _).IsValid,
                "Artwork exceeding 256px / 262,144 decoded byte bound must be rejected");

            // JPEG magic mismatch vs PNG payload rejected
            assert(!MediaControlsProtocolValidator.ValidateArtwork(art with { MimeType = MediaArtworkMimeTypes.Jpeg }, out _).IsValid,
                "MIME/magic mismatch must be rejected");

            // Oversized > 8,192 bytes rejected
            var huge = new byte[MediaControlsProtocolBounds.MaxEncodedArtworkBytes + 1];
            Array.Copy(validPng, huge, validPng.Length);
            var hugeArt = art with
            {
                ArtworkHash = MediaControlsProtocolValidator.ComputeEncodedArtworkSha256Hex(huge),
                DataBase64 = Convert.ToBase64String(huge)
            };
            assert(!MediaControlsProtocolValidator.ValidateArtwork(hugeArt, out _).IsValid,
                "Encoded artwork > 8,192 bytes must be rejected");
        });
    }

    internal static byte[] CreateSolidPngBytes(int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var ihdr = new byte[13];
        WriteBe32(ihdr, 0, (uint)width);
        WriteBe32(ihdr, 4, (uint)height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        WritePngChunk(ms, "IHDR", ihdr);

        var rowBytes = 1 + width * 4;
        var raw = new byte[rowBytes * height];
        for (var y = 0; y < height; y++)
        {
            raw[y * rowBytes] = 0; // filter None
            for (var x = 0; x < width; x++)
            {
                var idx = y * rowBytes + 1 + x * 4;
                raw[idx] = 200;
                raw[idx + 1] = 220;
                raw[idx + 2] = 75;
                raw[idx + 3] = 255;
            }
        }

        using var idatMs = new MemoryStream();
        using (var zlib = new ZLibStream(idatMs, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(raw, 0, raw.Length);
        }
        WritePngChunk(ms, "IDAT", idatMs.ToArray());
        WritePngChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream s, string type, byte[] data)
    {
        var lenBytes = new byte[4];
        WriteBe32(lenBytes, 0, (uint)data.Length);
        s.Write(lenBytes);
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);
        uint crc = 0xFFFFFFFF;
        foreach (var b in typeBytes.Concat(data))
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }
        crc ^= 0xFFFFFFFFu;
        var crcBytes = new byte[4];
        WriteBe32(crcBytes, 0, crc);
        s.Write(crcBytes);
    }

    private static void WriteBe32(byte[] buf, int offset, uint value)
    {
        buf[offset] = (byte)(value >> 24);
        buf[offset + 1] = (byte)(value >> 16);
        buf[offset + 2] = (byte)(value >> 8);
        buf[offset + 3] = (byte)value;
    }
}
