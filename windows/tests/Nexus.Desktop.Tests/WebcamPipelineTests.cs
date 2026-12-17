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

        // 7. Built-in Media Foundation H.264 decoder COM fallback (works without prebuilt Nexus.H264Decoder.dll)
        {
            using var decoder = new MfH264Decoder();
            assert(decoder.IsAvailable, "MfH264Decoder must initialize cleanly via native DLL or built-in Windows MF COM fallback");
            var buf = new byte[64 * 64 * 3 / 2];
            assert(decoder.Decode([], 0, 0, buf, out _) == -1, "Empty input must safely return -1");
            // Real portrait Annex B SPS+PPS+IDR regression (catches SafeArray COM typelib & resolution issues)
            if (decoder.IsAvailable)
            {
                byte[] portraitSpsPpsIdr = [
                    0x00, 0x00, 0x00, 0x01, 0x67, 0x42, 0xC0, 0x0A, 0xDA, 0x0F, 0x0A, 0x68, 0x40,
                    0x00, 0x00, 0x00, 0x01, 0x68, 0xCE, 0x38, 0x80,
                    0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84, 0x21, 0xA0
                ];
                var realBuf = new byte[240 * 320 * 3 / 2];
                var realRc = decoder.Decode(portraitSpsPpsIdr, portraitSpsPpsIdr.Length, 1000, realBuf, out var realFrame);
                assert(realRc == 1 && realFrame.Width == 240 && realFrame.Height == 320 && realFrame.PayloadBytes == realBuf.Length,
                    $"MfH264Decoder must decode real portrait H.264 stream cleanly (rc={realRc}, w={realFrame.Width}, h={realFrame.Height})");
            }
            decoder.Reset();
            assert(decoder.IsAvailable, "Reset preserves decoder availability");
            decoder.Dispose();
            assert(!decoder.IsAvailable, "Dispose transitions decoder availability to false");
            assert(decoder.Decode([0, 0, 0, 1, 0x67], 5, 0, buf, out _) == -1, "Decode after Dispose must safely return -1");
        }

        // 8. Non-blocking MainViewModel behavior when VirtualCamera DLL is missing on dev PC
        {
            var env = new TestMissingVcamEnv();
            var vcam = new Nexus.Desktop.Services.VirtualCameraService(env);
            assert(vcam.CurrentSnapshot.Availability == Nexus.Desktop.Services.VirtualCameraAvailability.ComponentMissing,
                "Simulated missing DLL reports ComponentMissing");

            // Verify decoupled properties using Nexus.Desktop.ViewModels.MainViewModel with online phone
            var tempDir = Path.Combine(Path.GetTempPath(), $"nexus-vm-vcam-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var ctrl = new TestOnlineWebcamController();
                var vm = new Nexus.Desktop.ViewModels.MainViewModel(
                    ctrl,
                    new TestImmediateUiDispatcher(),
                    qrRenderer: _ => null,
                    settingsStore: new Nexus.Desktop.Services.DesktopSettingsStore(tempDir),
                    virtualCameraService: vcam);
                try
                {
                    assert(!vm.HasWebcamError, "Missing external Virtual Camera DLL must NOT block webcam with HasWebcamError");
                    assert(vm.WebcamActiveErrorText == string.Empty, "WebcamActiveErrorText must be empty when no stream error occurred");
                    assert(vm.CanStartWebcamFromWindows, "Green Start webcam button must remain enabled for in-app preview when phone is online");
                    assert(vm.WebcamTileStateLabel == "Ready", "Webcam tile must report Ready instead of Error");
                    assert(vm.HasVirtualCameraSetupNotice && vm.IsVirtualCameraComponentMissing,
                        "Non-blocking virtual camera setup banner must surface missing external driver guidance");
                }
                finally
                {
                    vm.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        pass("WebcamPipeline session auth, stale-generation guard, seqlock IPC publisher, NV12 rotation, portrait header, remote commands, BGRA preview, and Annex B validation");
    }

    private sealed class TestImmediateUiDispatcher : Nexus.Desktop.ViewModels.IUiDispatcher
    {
        public void Invoke(Action action) => action();
    }

    private sealed class TestMissingVcamEnv : Nexus.Desktop.Services.IVirtualCameraEnvironment
    {
        public int GetOsBuild() => 26300;
        public string? FindNativeDllPath() => null;
        public string? FindControlExePath() => null;
        public bool IsComRegisteredInHive(bool localMachine, string clsid) => false;
        public Nexus.Desktop.Services.VirtualCameraOperationResult RunRegSvr32(string dllPath, bool unregister) => new(false, "n/a");
        public Nexus.Desktop.Services.VirtualCameraOperationResult RunControlCommand(string controlExePath, string command) => new(false, "n/a");
        public bool TrySetCrossProcessDiagnosticMode(bool enabled, out string? error) { error = null; return false; }
        public bool TryGetCrossProcessDiagnosticMode(out bool enabled, out string? error) { enabled = false; error = null; return true; }
    }

    private sealed class TestOnlineWebcamController : Nexus.Runtime.INexusHostController
    {
        public Nexus.Runtime.HostStatusSnapshot CurrentStatus { get; } = new(
            Nexus.Runtime.HostLifecycleState.Running, "host-vc", "PC", "pin", Path.GetTempPath(), 5443, ["https://127.0.0.1:5443"], false, [], null);
#pragma warning disable CS0067
        public event Action<Nexus.Runtime.HostStatusSnapshot>? StatusChanged;
        public event Action? DevicesChanged;
        public event Action<Nexus.Host.Pairing.PendingApprovalRequest>? PairingApprovalRequested;
        public event Action<Nexus.Runtime.PairingLifecycleEvent>? PairingStateChanged;
        public event Action<string, string, string>? ChatMessageReceived;
        public event Action<string, long>? PongReceived;
        public event Action<string>? LogEmitted;
        public event Action<Nexus.Host.Transfers.FileTransferSnapshot>? FileTransferUpdated;
        public event Action? TransferQueueChanged;
        public event Action<Nexus.Host.Clipboard.ClipboardSyncSnapshot>? ClipboardUpdated;
        public event Func<string, uint?, string?, bool>? ApplyLocalClipboardRequested;
        public event Action<Nexus.Host.Notifications.NotificationFeedSnapshot>? NotificationsUpdated;
        public event Action<Nexus.Host.Notifications.NotificationAlertEvent>? NotificationAlertRequested;
        public event Action? DeviceTelemetryChanged;
        public event Action? MediaStateChanged;
        public event Action? DeviceControlsChanged;
        public event Action<WebcamStatusSnapshot>? WebcamStatusChanged;
        public event Action<byte[], int, int, ulong>? WebcamPreviewFrameReady;
        public event Action? WebcamPreviewCleared;
        public event Action<WebcamRemoteState>? WebcamRemoteStateChanged;
        public event Action<WebcamCommandAck>? WebcamCommandAckReceived;
        public event Action<string>? WebcamPhoneSessionStarted;
#pragma warning restore CS0067
        public Task<bool> StartAsync(int port = 5443, CancellationToken ct = default) => Task.FromResult(true);
        public Task StopAsync() => Task.CompletedTask;
        public Nexus.Core.Protocol.QrPairingPayload? CreatePairingSession(out string? errorMessage) { errorMessage = null; return null; }
        public bool CancelPairing() => false;
        public bool ApprovePairing(string pairingId) => false;
        public bool RejectPairing(string pairingId) => false;
        public IReadOnlyList<Nexus.Host.Storage.TrustedDeviceRecord> ListTrustedDevices() =>
            [new Nexus.Host.Storage.TrustedDeviceRecord("ph-1", "SM-A166P", "android", "spki", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null)];
        public IReadOnlyList<Nexus.Runtime.AuthenticatedSessionInfo> GetAuthenticatedSessions() =>
            [new Nexus.Runtime.AuthenticatedSessionInfo("s-1", "ph-1", "SM-A166P", "android", DateTimeOffset.UtcNow, [Capabilities.DeviceInfoV1])];
        public Task<Nexus.Runtime.DisconnectDeviceOutcome> DisconnectDeviceAsync(string deviceId, CancellationToken ct = default) =>
            Task.FromResult(new Nexus.Runtime.DisconnectDeviceOutcome(false, false, "n/a"));
        public bool RevokeDevice(string deviceId) => false;
        public Nexus.Runtime.SendMessageOutcome SendChatMessage(string deviceId, string text) => new(false);
        public bool SendPing(string deviceId) => false;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
