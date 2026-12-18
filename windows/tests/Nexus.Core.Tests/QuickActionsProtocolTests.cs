using System.Text;
using Nexus.Core.Protocol;

static class QuickActionsProtocolTests
{
    public static void RunAll(Action<string, Action> runTest, Action<bool, string> assert)
    {
        runTest("FindPhoneProtocolValidator enforces bounds and valid actions", () =>
        {
            var validCmd = new FindPhoneCommandPayload("sess-1", FindPhoneActions.Ring, 45, true, "cmd-1");
            assert(FindPhoneProtocolValidator.ValidateCommand(validCmd, 512).IsValid, "Valid ring command must pass");

            var badDur = new FindPhoneCommandPayload("sess-1", FindPhoneActions.Ring, 2, false);
            assert(!FindPhoneProtocolValidator.ValidateCommand(badDur, 256).IsValid, "Duration < 5 must fail");

            var badAct = new FindPhoneCommandPayload("sess-1", "explode", 30, false);
            assert(!FindPhoneProtocolValidator.ValidateCommand(badAct, 256).IsValid, "Unknown action must fail");

            var huge = FindPhoneProtocolValidator.ValidateCommand(validCmd, FindPhoneProtocolBounds.MaxEnvelopeBytes + 1);
            assert(!huge.IsValid && huge.ErrorCode == ProtocolErrorCodes.PayloadTooLarge, "Oversized envelope must fail");

            var status = new FindPhoneStatusPayload(1, "2026-12-17T00:00:00Z", FindPhoneStates.Ringing, true, 40, "ring_started");
            assert(FindPhoneProtocolValidator.ValidateStatus(status, 256).IsValid, "Valid status must pass");
        });

        runTest("PcRemoteProtocolValidator enforces key whitelist, bounds, and safety", () =>
        {
            var okMove = new PcRemoteCommandPayload("s1", PcRemoteActions.PointerMove, Dx: 120, Dy: -80);
            assert(PcRemoteProtocolValidator.ValidateCommand(okMove, 200).IsValid, "Valid pointer move must pass");

            var badMove = new PcRemoteCommandPayload("s1", PcRemoteActions.PointerMove, Dx: 5000, Dy: 0);
            assert(!PcRemoteProtocolValidator.ValidateCommand(badMove, 200).IsValid, "Excessive pointer delta must fail");

            var okKey = new PcRemoteCommandPayload("s1", PcRemoteActions.KeyTap, Key: "f5");
            assert(PcRemoteProtocolValidator.ValidateCommand(okKey, 200).IsValid, "Whitelisted key f5 must pass");

            var badKey = new PcRemoteCommandPayload("s1", PcRemoteActions.KeyTap, Key: "win_r");
            assert(!PcRemoteProtocolValidator.ValidateCommand(badKey, 200).IsValid, "Unwhitelisted key must fail");

            var okVol = new PcRemoteCommandPayload("s1", PcRemoteActions.SetVolume, Percent: 75);
            assert(PcRemoteProtocolValidator.ValidateCommand(okVol, 200).IsValid, "Valid volume 75% must pass");

            var badVol = new PcRemoteCommandPayload("s1", PcRemoteActions.SetVolume, Percent: 105);
            assert(!PcRemoteProtocolValidator.ValidateCommand(badVol, 200).IsValid, "Out-of-range volume must fail");

            var okPres = new PcRemoteCommandPayload("s1", PcRemoteActions.Presentation, Text: PcRemotePresentationCommands.Next);
            assert(PcRemoteProtocolValidator.ValidateCommand(okPres, 200).IsValid, "Valid presentation action must pass");
        });

        runTest("ScreenMirrorBinaryProtocol encodes and decodes NXSM packets cleanly", () =>
        {
            var bytes = new byte[] { 0, 0, 0, 1, 0x65, 0x88, 0x84 };
            var pkt = new WebcamBinaryProtocol.FramePacket(
                StreamGeneration: 7,
                SequenceNumber: 42,
                PresentationTimeUs: 1234567,
                Width: 1280,
                Height: 720,
                RotationDegrees: 0,
                CodecConfigVersion: 1,
                Flags: WebcamBinaryProtocol.FrameFlags.KeyFrame,
                Payload: bytes);

            var encoded = ScreenMirrorBinaryProtocol.Encode(pkt);
            assert(encoded.Length == ScreenMirrorBinaryProtocol.HeaderSizeBytes + bytes.Length, "Encoded packet length must match");
            assert(ScreenMirrorBinaryProtocol.TryDecode(encoded, out var decoded, out var err), $"Decode must succeed: {err}");
            assert(decoded is not null && decoded.StreamGeneration == 7 && decoded.SequenceNumber == 42 && decoded.Width == 1280 && decoded.IsKeyFrame,
                "Decoded header fields must match");

            encoded[0] ^= 0xFF;
            assert(!ScreenMirrorBinaryProtocol.TryDecode(encoded, out _, out _), "Corrupted magic must be rejected");
        });

        runTest("PcDisplayBinaryProtocol encodes and decodes NXDP packets cleanly", () =>
        {
            var jpeg = Encoding.ASCII.GetBytes("FAKEJPEG");
            var pkt = new PcDisplayBinaryProtocol.DisplayFramePacket(
                StreamGeneration: 3,
                SequenceNumber: 9,
                Width: 1920,
                Height: 1080,
                Flags: PcDisplayBinaryProtocol.FrameFlags.KeyFrame,
                Payload: jpeg);

            var encoded = PcDisplayBinaryProtocol.Encode(pkt);
            assert(encoded.Length == PcDisplayBinaryProtocol.HeaderSizeBytes + jpeg.Length, "Encoded NXDP length mismatch");
            assert(PcDisplayBinaryProtocol.TryDecode(encoded, out var decoded, out var err), $"NXDP decode failed: {err}");
            assert(decoded is not null && decoded.Width == 1920 && decoded.Height == 1080 && decoded.SequenceNumber == 9, "Decoded NXDP fields mismatch");

            encoded[4] = 99;
            assert(!PcDisplayBinaryProtocol.TryDecode(encoded, out _, out _), "Unsupported NXDP version must fail");
        });

        runTest("CallsProtocolValidator enforces dial number sanitization, bounds, and chunk invariants", () =>
        {
            assert(CallsProtocolValidator.SanitizeDialableNumber("+91 98765-43210") == "+91 98765-43210", "E.164 formatting must pass");
            assert(CallsProtocolValidator.SanitizeDialableNumber("tel://123") is null, "Scheme injection must fail");
            assert(CallsProtocolValidator.SanitizeDialableNumber("123;pause") is null, "Command delimiter must fail");
            assert(CallsProtocolValidator.ValidateCommand(new CallsCommandPayload("c1", CallsActions.Dial, "+1 555 0100", Provider: CallsProviders.Sim, SimId: "sim-1"), 256).IsValid,
                "Valid dial command with SIM slot must pass");
            assert(CallsProtocolValidator.ValidateCommand(new CallsCommandPayload("c1b", CallsActions.OpenSms, "+1 555 0100", Provider: CallsProviders.WhatsApp), 256).IsValid,
                "Valid open_sms command with WhatsApp provider must pass");
            assert(!CallsProtocolValidator.ValidateCommand(new CallsCommandPayload("c1c", CallsActions.Dial, "+1 555 0100", Provider: "telegram"), 256).IsValid,
                "Unsupported provider must fail");
            assert(!CallsProtocolValidator.ValidateCommand(new CallsCommandPayload("c2", CallsActions.Dial, "bad!"), 256).IsValid,
                "Invalid dial characters must fail");
            assert(!CallsProtocolValidator.ValidateCommand(new CallsCommandPayload("c2b", CallsActions.OpenSms, "   "), 256).IsValid,
                "open_sms without valid phone number must fail");
            assert(CallsProtocolValidator.ValidateSnapshot(
                new CallsSnapshotPayload(
                    1, "sync-1", CallsSnapshotKinds.Contacts, 0, 1, 1,
                    Contacts: [new ContactEntryDto("ct-1", "Asha", "+919999900000", "Mobile")]),
                512).IsValid, "Valid contacts snapshot must pass");
            assert(!CallsProtocolValidator.ValidateSnapshot(
                new CallsSnapshotPayload(1, "sync-1", CallsSnapshotKinds.Recents, 1, 1, 0), 256).IsValid,
                "Out-of-range ChunkIndex must fail");
        });
    }
}
