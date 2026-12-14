using System.IO;
using System.IO.MemoryMappedFiles;
using Nexus.Core.Protocol;
using Nexus.Runtime.Webcam;

internal static class WebcamPipelineTests
{
    public static void RunAll(Action<string> pass, Action<bool, string> assert)
    {
        // 1. WebcamSessionRegistry: token auth, expiry, stale generation, stop
        {
            var registry = new WebcamSessionRegistry();
            assert(!registry.ValidateVideoToken("missing", "missing", out _, out _),
                "Unauthenticated webcam socket must be rejected when no session exists");

            var sess = registry.Authorize("phone-1", "Edge 50 Fusion", 1280, 720, 30, TimeSpan.FromMinutes(5));
            assert(sess.SessionToken.Length == 64, "Session token must be 256-bit hex");

            assert(registry.ValidateVideoToken(sess.SessionId, sess.SessionToken, out var okSess, out _) && okSess is not null,
                "Valid sessionId + token must authenticate");
            assert(!registry.ValidateVideoToken("wrong", sess.SessionToken, out _, out _),
                "Wrong sessionId must be rejected");
            assert(!registry.ValidateVideoToken(sess.SessionId, "wrong-token", out _, out _),
                "Wrong session token must be rejected");

            assert(registry.ValidatePacketGeneration(sess.SessionId, 1), "Generation 1 accepted");
            assert(registry.ValidatePacketGeneration(sess.SessionId, 2), "Generation 2 advances session");
            assert(!registry.ValidatePacketGeneration(sess.SessionId, 1), "Stale generation 1 rejected");

            var expired = registry.Authorize("phone-1", "Edge 50 Fusion", 1280, 720, 30, TimeSpan.FromMilliseconds(-10));
            assert(!registry.ValidateVideoToken(expired.SessionId, expired.SessionToken, out _, out _),
                "Expired session token must be rejected");

            registry.Stop();
            assert(registry.Current is null, "Stop clears active webcam session");
        }

        // 2. WebcamFramePublisher: file-backed seqlock IPC write + validate + clear
        {
            var tempPath = Path.Combine(Path.GetTempPath(), $"nexus-vcam-test-{Guid.NewGuid():N}.bin");
            try
            {
                using (var pub = new WebcamFramePublisher(tempPath))
                {
                    var nv12 = new byte[640 * 480 * 3 / 2];
                    nv12[0] = 0x7A;
                    assert(pub.PublishNv12(nv12, 640, 480, 640),
                        "PublishNv12 writes valid 640x480 frame");

                    // Read back header using a fresh FileStream (matching cross-process reader).
                    byte[] header;
                    using (var fs = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var mmf = MemoryMappedFile.CreateFromFile(fs, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, false))
                    using (var view = mmf.CreateViewAccessor(0, WebcamFramePublisher.HeaderSizeBytes, MemoryMappedFileAccess.Read))
                    {
                        header = new byte[WebcamFramePublisher.HeaderSizeBytes];
                        view.ReadArray(0, header, 0, header.Length);
                        assert(WebcamFramePublisher.ValidateHeaderBytes(header, nowHns: BitConverter.ToInt64(header, 40) + 10_000L),
                            "Published shared-memory header validates cleanly against SharedMemoryFrameProtocol contract");

                        pub.Clear();
                        view.ReadArray(0, header, 0, header.Length);
                        assert(!WebcamFramePublisher.ValidateHeaderBytes(header, nowHns: BitConverter.ToInt64(header, 40) + 10_000L),
                            "Clear() immediately invalidates shared-memory frame so standby resumes");
                    }
                }
            }
            finally
            {
                try { File.Delete(tempPath); } catch { }
            }
        }

        // 3. Annex B start-code detection
        {
            assert(WebcamStreamMetrics.ContainsAnnexBStartCode([0, 0, 0, 1, 0x67]), "4-byte Annex B detected");
            assert(WebcamStreamMetrics.ContainsAnnexBStartCode([0, 0, 1, 0x65]), "3-byte Annex B detected");
            assert(!WebcamStreamMetrics.ContainsAnnexBStartCode([0, 0, 0, 2, 0x65]), "Non-Annex B rejected");
        }

        // 4. NV12 stride-aware clockwise rotation (0, 90, 180, 270) with asymmetric corners & UV alignment
        {
            const int srcW = 6, srcH = 4, srcStride = 8; // Padded stride > width
            var src = new byte[srcStride * srcH * 3 / 2];
            // Distinct corner Y markers
            src[0 * srcStride + 0] = 11;              // Top-Left
            src[0 * srcStride + (srcW - 1)] = 22;     // Top-Right
            src[(srcH - 1) * srcStride + 0] = 33;     // Bottom-Left
            src[(srcH - 1) * srcStride + (srcW - 1)] = 44; // Bottom-Right
            // Distinct top-left UV pair
            var uvBase = srcStride * srcH;
            src[uvBase + 0] = 201; // U
            src[uvBase + 1] = 102; // V

            var dst = new byte[srcW * srcH * 3 / 2];

            // 0° (strips stride padding)
            assert(Nv12Transform.RotateClockwise(src, srcW, srcH, srcStride, 0, dst, out var w0, out var h0, out var s0, out _), "0° rotation ok");
            assert(w0 == 6 && h0 == 4 && s0 == 6 && dst[0] == 11 && dst[5] == 22 && dst[3 * 6] == 33 && dst[3 * 6 + 5] == 44, "0° corners exact");
            assert(dst[24] == 201 && dst[25] == 102, "0° UV pair preserved");

            // 90° CW: 6x4 -> 4x6; TL(0,0)->TR(3,0), TR(5,0)->BR(3,5), BL(0,3)->TL(0,0), BR(5,3)->BL(0,5)
            assert(Nv12Transform.RotateClockwise(src, srcW, srcH, srcStride, 90, dst, out var w90, out var h90, out _, out _), "90° rotation ok");
            assert(w90 == 4 && h90 == 6, "90° swaps dimensions");
            assert(dst[0 * 4 + 3] == 11 && dst[5 * 4 + 3] == 22 && dst[0 * 4 + 0] == 33 && dst[5 * 4 + 0] == 44, "90° CW corners exact");
            assert(dst[24 + 0 * 4 + 2] == 201 && dst[24 + 0 * 4 + 3] == 102, "90° CW UV pair moved to top-right without swap");

            // 180°: 6x4 -> 6x4; TL->BR, TR->BL, BL->TR, BR->TL
            assert(Nv12Transform.RotateClockwise(src, srcW, srcH, srcStride, 180, dst, out var w180, out var h180, out _, out _), "180° rotation ok");
            assert(w180 == 6 && h180 == 4, "180° preserves dimensions");
            assert(dst[3 * 6 + 5] == 11 && dst[3 * 6 + 0] == 22 && dst[0 * 6 + 5] == 33 && dst[0 * 6 + 0] == 44, "180° corners exact");

            // 270° CW: 6x4 -> 4x6; TL(0,0)->BL(0,5), TR(5,0)->TL(0,0), BL(0,3)->BR(3,5), BR(5,3)->TR(3,0)
            assert(Nv12Transform.RotateClockwise(src, srcW, srcH, srcStride, 270, dst, out var w270, out var h270, out _, out _), "270° rotation ok");
            assert(w270 == 4 && h270 == 6, "270° swaps dimensions");
            assert(dst[5 * 4 + 0] == 11 && dst[0 * 4 + 0] == 22 && dst[5 * 4 + 3] == 33 && dst[0 * 4 + 3] == 44, "270° CW corners exact");
        }

        // 5. Rotated portrait 720x1280 header validates in shared-memory contract
        {
            var hdr = new byte[WebcamFramePublisher.HeaderSizeBytes];
            var now = 100_000_000L;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0, 4), WebcamFramePublisher.SharedFrameMagic);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4, 4), WebcamFramePublisher.SharedFrameVersion);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(8, 4), 720);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(12, 4), 1280);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(16, 4), 720);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(20, 4), 1);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(24, 4), 720 * 1280 * 3 / 2);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(28, 4), 1);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(hdr.AsSpan(32, 8), 2);
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(hdr.AsSpan(40, 8), now);
            assert(WebcamFramePublisher.ValidateHeaderBytes(hdr, now + 10_000L), "Rotated portrait 720x1280 header must be valid");
        }

        // 6. Remote camera command validation & NV12->BGRA32 preview + mirror
        {
            assert(WebcamProtocolConstants.IsSupportedRemoteCommand(WebcamProtocolConstants.CmdSwitchCamera), "switch_camera supported");
            assert(WebcamProtocolConstants.IsSupportedRemoteCommand(WebcamProtocolConstants.CmdSetZoom), "set_zoom supported");
            assert(WebcamProtocolConstants.IsSupportedRemoteCommand(WebcamProtocolConstants.CmdPause), "pause supported");
            assert(!WebcamProtocolConstants.IsSupportedRemoteCommand("arbitrary_exec"), "unknown remote command rejected");

            var nv12 = new byte[4 * 4 * 3 / 2];
            Array.Fill(nv12, (byte)128);
            nv12[0] = 235; // bright white pixel at top-left
            var bgra = new byte[4 * 4 * 4];
            assert(Nv12Transform.ConvertNv12ToBgra32(nv12, 4, 4, 4, bgra), "NV12->BGRA32 succeeds");
            assert(bgra[0] > 200 && bgra[1] > 200 && bgra[2] > 200 && bgra[3] == 255, "White NV12 pixel converts cleanly to BGRA32");
            Nv12Transform.MirrorNv12InPlace(nv12, 4, 4, 4);
            assert(nv12[3] == 235 && nv12[0] == 128, "MirrorNv12InPlace flips horizontal pixel positions");

            // Portrait 8x12 -> landscape 12x8 Fill mode crops centered region cleanly without borders
            var portrait = new byte[8 * 12 * 3 / 2];
            Array.Fill(portrait, (byte)128);
            // Mark top band (should be cropped out) dark and center band bright
            for (var y = 0; y < 12; y++)
            {
                byte luma = (y >= 3 && y <= 8) ? (byte)210 : (byte)20;
                Array.Fill(portrait, luma, y * 8, 8);
            }
            var landscape = new byte[12 * 8 * 3 / 2];
            assert(Nv12Transform.CropAndScaleFillNv12(portrait, 8, 12, 8, landscape, 12, 8), "Fill mode crops portrait to landscape");
            assert(landscape[0] == 210 && landscape[12 * 4 + 6] == 210, "Fill mode preserves centered upright content with zero dark bars");
        }

        pass("WebcamPipeline session auth, stale-generation guard, seqlock IPC publisher, NV12 rotation, portrait header, remote commands, BGRA preview, and Annex B validation");
    }
}
