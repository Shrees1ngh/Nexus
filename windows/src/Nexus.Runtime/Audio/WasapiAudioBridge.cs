using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Nexus.Runtime.Audio;

/// <summary>
/// Built-in Windows CoreAudio (WASAPI) loopback capture and PCM playback using
/// standard COM interfaces (zero third-party native audio dependencies).
/// </summary>
internal static class WasapiAudioBridge
{
    private static readonly Guid ClsidMmDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IidIAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    private static readonly Guid IidIAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    private static readonly Guid IidIAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly Guid KsDataFormatSubTypeIeeeFloat = new("00000003-0000-0010-8000-00AA00389B71");

    private const int ClsctxAll = 0x17;
    private const int EDataFlowRender = 0;
    private const int ERoleConsole = 0;
    private const int AudClntShareModeShared = 0;
    private const uint AudClntStreamFlagsLoopback = 0x00020000;
    private const uint AudClntStreamFlagsAutoConvertPcm = 0x80000000;
    private const uint AudClntStreamFlagsSrcDefaultQuality = 0x08000000;
    private const uint AudClntBufferFlagsSilent = 0x2;
    private const ushort WaveFormatPcm = 1;
    private const ushort WaveFormatIeeeFloat = 3;
    private const ushort WaveFormatExtensible = 0xFFFE;

    internal sealed class LoopbackCapturer : IDisposable
    {
        private readonly Action<ReadOnlyMemory<byte>> _onPcmFrame;
        private readonly Action<string>? _log;
        private readonly CancellationTokenSource _cts = new();
        private readonly Thread _thread;

        public LoopbackCapturer(Action<ReadOnlyMemory<byte>> onPcmFrame, Action<string>? log = null)
        {
            _onPcmFrame = onPcmFrame;
            _log = log;
            _thread = new Thread(RunLoop)
            {
                IsBackground = true,
                Name = "NexusWasapiLoopback",
                Priority = ThreadPriority.AboveNormal
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }

        private void RunLoop()
        {
            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            IAudioClient? client = null;
            IAudioCaptureClient? capture = null;
            EndpointMuteScope? muteScope = null;
            var mixFmtPtr = IntPtr.Zero;

            try
            {
                var usedProcessLoopback = false;
                if (ProcessLoopbackInterop.TryActivateExcludeSelfClient(out var procClientObj, _log) &&
                    procClientObj is IAudioClient procClient)
                {
                    var pcmFmtPtr = ProcessLoopbackInterop.AllocatePcm48kStereo16Format();
                    try
                    {
                        var hrInit = procClient.Initialize(
                            AudClntShareModeShared,
                            AudClntStreamFlagsLoopback | AudClntStreamFlagsAutoConvertPcm | AudClntStreamFlagsSrcDefaultQuality,
                            800_000,
                            0,
                            pcmFmtPtr,
                            IntPtr.Zero);
                        if (hrInit >= 0)
                        {
                            client = procClient;
                            mixFmtPtr = pcmFmtPtr;
                            usedProcessLoopback = true;
                            muteScope = EndpointMuteScope.TryMuteDefaultRender(_log);
                        }
                        else
                        {
                            _log?.Invoke($"[Audio] Process Loopback Initialize failed (hr=0x{hrInit:X8}); falling back to endpoint loopback.");
                            Marshal.FreeCoTaskMem(pcmFmtPtr);
                            Marshal.ReleaseComObject(procClient);
                        }
                    }
                    catch
                    {
                        Marshal.FreeCoTaskMem(pcmFmtPtr);
                        Marshal.ReleaseComObject(procClient);
                        throw;
                    }
                }

                if (!usedProcessLoopback)
                {
                    var enumType = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator, throwOnError: true)!;
                    enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
                    Marshal.ThrowExceptionForHR(enumerator.GetDefaultAudioEndpoint(EDataFlowRender, ERoleConsole, out device));
                    var iidClient = IidIAudioClient;
                    Marshal.ThrowExceptionForHR(device.Activate(ref iidClient, ClsctxAll, IntPtr.Zero, out var clientObj));
                    client = (IAudioClient)clientObj;

                    Marshal.ThrowExceptionForHR(client.GetMixFormat(out mixFmtPtr));

                    // Initialize shared-mode loopback on the endpoint's native mix format (40 ms buffer).
                    Marshal.ThrowExceptionForHR(client.Initialize(
                        AudClntShareModeShared,
                        AudClntStreamFlagsLoopback,
                        400_000,
                        0,
                        mixFmtPtr,
                        IntPtr.Zero));
                }

                var fmt = ReadWaveFormat(mixFmtPtr);

                var iidCapture = IidIAudioCaptureClient;
                Marshal.ThrowExceptionForHR(client!.GetService(ref iidCapture, out var capObj));
                capture = (IAudioCaptureClient)capObj;
                Marshal.ThrowExceptionForHR(client.Start());

                const int targetBytes = Nexus.Core.Protocol.AudioBridgeProtocolConstants.PcmBytesPerFrame;
                var accum = new byte[targetBytes * 4];
                var accumLen = 0;

                while (!_cts.IsCancellationRequested)
                {
                    Marshal.ThrowExceptionForHR(capture.GetNextPacketSize(out var packetFrames));
                    if (packetFrames == 0)
                    {
                        Thread.Sleep(2);
                        continue;
                    }

                    while (packetFrames > 0 && !_cts.IsCancellationRequested)
                    {
                        Marshal.ThrowExceptionForHR(capture.GetBuffer(out var dataPtr, out var numFrames, out var flags, out _, out _));
                        try
                        {
                            if (numFrames > 0)
                            {
                                var converted = ConvertTo48kStereoPcm16(
                                    dataPtr,
                                    (int)numFrames,
                                    fmt,
                                    (flags & AudClntBufferFlagsSilent) != 0);

                                if (accumLen + converted.Length > accum.Length)
                                {
                                    Array.Resize(ref accum, Math.Max(accum.Length * 2, accumLen + converted.Length));
                                }
                                Buffer.BlockCopy(converted, 0, accum, accumLen, converted.Length);
                                accumLen += converted.Length;

                                while (accumLen >= targetBytes)
                                {
                                    var frame = new byte[targetBytes];
                                    Buffer.BlockCopy(accum, 0, frame, 0, targetBytes);
                                    _onPcmFrame(frame);
                                    accumLen -= targetBytes;
                                    if (accumLen > 0)
                                    {
                                        Buffer.BlockCopy(accum, targetBytes, accum, 0, accumLen);
                                    }
                                }
                            }
                        }
                        finally
                        {
                            capture.ReleaseBuffer(numFrames);
                        }

                        Marshal.ThrowExceptionForHR(capture.GetNextPacketSize(out packetFrames));
                    }
                }

                try { client.Stop(); } catch { }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[Audio] WASAPI loopback stopped: {ex.Message}");
            }
            finally
            {
                muteScope?.Dispose();
                if (mixFmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixFmtPtr);
                if (capture is not null) Marshal.FinalReleaseComObject(capture);
                if (client is not null) Marshal.FinalReleaseComObject(client);
                if (device is not null) Marshal.FinalReleaseComObject(device);
                if (enumerator is not null) Marshal.FinalReleaseComObject(enumerator);
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _thread.Join(1500); } catch { }
            _cts.Dispose();
        }
    }

    internal sealed class PcmPlayer : IDisposable
    {
        private readonly Action<string>? _log;
        private readonly CancellationTokenSource _cts = new();
        private readonly System.Collections.Concurrent.ConcurrentQueue<byte[]> _queue = new();
        private readonly AutoResetEvent _dataSignal = new(false);
        private readonly Thread _thread;

        public PcmPlayer(Action<string>? log = null)
        {
            _log = log;
            _thread = new Thread(RunLoop)
            {
                IsBackground = true,
                Name = "NexusWasapiPlayer",
                Priority = ThreadPriority.AboveNormal
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }

        public void Enqueue(ReadOnlySpan<byte> pcm48kStereo16)
        {
            if (_cts.IsCancellationRequested || pcm48kStereo16.IsEmpty) return;
            while (_queue.Count >= 12 && _queue.TryDequeue(out _)) { }
            _queue.Enqueue(pcm48kStereo16.ToArray());
            _dataSignal.Set();
        }

        private void RunLoop()
        {
            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            IAudioClient? client = null;
            IAudioRenderClient? render = null;
            var fmtPtr = IntPtr.Zero;

            try
            {
                var enumType = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator, throwOnError: true)!;
                enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
                Marshal.ThrowExceptionForHR(enumerator.GetDefaultAudioEndpoint(EDataFlowRender, ERoleConsole, out device));
                var iidClient = IidIAudioClient;
                Marshal.ThrowExceptionForHR(device.Activate(ref iidClient, ClsctxAll, IntPtr.Zero, out var clientObj));
                client = (IAudioClient)clientObj;

                // Request 48kHz 16-bit stereo PCM with built-in WASAPI auto-convert + SRC.
                fmtPtr = AllocPcm16Format(48_000, 2);
                Marshal.ThrowExceptionForHR(client.Initialize(
                    AudClntShareModeShared,
                    AudClntStreamFlagsAutoConvertPcm | AudClntStreamFlagsSrcDefaultQuality,
                    1_000_000, // 100 ms
                    0,
                    fmtPtr,
                    IntPtr.Zero));

                Marshal.ThrowExceptionForHR(client.GetBufferSize(out var bufferFrames));
                var iidRender = IidIAudioRenderClient;
                Marshal.ThrowExceptionForHR(client.GetService(ref iidRender, out var renderObj));
                render = (IAudioRenderClient)renderObj;
                Marshal.ThrowExceptionForHR(client.Start());

                byte[]? pending = null;
                var pendingOffset = 0;

                while (!_cts.IsCancellationRequested)
                {
                    if (pending is null && !_queue.TryDequeue(out pending))
                    {
                        _dataSignal.WaitOne(10);
                        continue;
                    }

                    Marshal.ThrowExceptionForHR(client.GetCurrentPadding(out var padding));
                    var availFrames = (int)(bufferFrames - padding);
                    if (availFrames <= 0)
                    {
                        Thread.Sleep(4);
                        continue;
                    }

                    const int bytesPerFrame = 4; // 2ch * 16-bit
                    var remainingFrames = (pending.Length - pendingOffset) / bytesPerFrame;
                    var framesToWrite = Math.Min(availFrames, remainingFrames);
                    if (framesToWrite <= 0)
                    {
                        pending = null;
                        pendingOffset = 0;
                        continue;
                    }

                    Marshal.ThrowExceptionForHR(render.GetBuffer((uint)framesToWrite, out var dstPtr));
                    try
                    {
                        Marshal.Copy(pending, pendingOffset, dstPtr, framesToWrite * bytesPerFrame);
                    }
                    finally
                    {
                        render.ReleaseBuffer((uint)framesToWrite, 0);
                    }

                    pendingOffset += framesToWrite * bytesPerFrame;
                    if (pendingOffset >= pending.Length)
                    {
                        pending = null;
                        pendingOffset = 0;
                    }
                }

                try { client.Stop(); } catch { }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[Audio] WASAPI player stopped: {ex.Message}");
            }
            finally
            {
                if (fmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fmtPtr);
                if (render is not null) Marshal.FinalReleaseComObject(render);
                if (client is not null) Marshal.FinalReleaseComObject(client);
                if (device is not null) Marshal.FinalReleaseComObject(device);
                if (enumerator is not null) Marshal.FinalReleaseComObject(enumerator);
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _dataSignal.Set();
            try { _thread.Join(1500); } catch { }
            _dataSignal.Dispose();
            _cts.Dispose();
        }
    }

    private readonly record struct MixFormat(int SampleRate, int Channels, int BitsPerSample, bool IsFloat);

    private static MixFormat ReadWaveFormat(IntPtr ptr)
    {
        var tag = (ushort)Marshal.ReadInt16(ptr, 0);
        var channels = (ushort)Marshal.ReadInt16(ptr, 2);
        var sampleRate = Marshal.ReadInt32(ptr, 4);
        var bitsPerSample = (ushort)Marshal.ReadInt16(ptr, 14);
        var isFloat = tag == WaveFormatIeeeFloat;
        if (tag == WaveFormatExtensible && Marshal.ReadInt16(ptr, 16) >= 22)
        {
            var subBytes = new byte[16];
            Marshal.Copy(IntPtr.Add(ptr, 24), subBytes, 0, 16);
            isFloat = new Guid(subBytes) == KsDataFormatSubTypeIeeeFloat;
        }
        return new MixFormat(sampleRate, Math.Max((int)channels, 1), Math.Max((int)bitsPerSample, 16), isFloat);
    }

    private static IntPtr AllocPcm16Format(int sampleRate, int channels)
    {
        var ptr = Marshal.AllocCoTaskMem(18);
        var blockAlign = (short)(channels * 2);
        var avgBytesPerSec = sampleRate * blockAlign;
        Marshal.WriteInt16(ptr, 0, (short)WaveFormatPcm);
        Marshal.WriteInt16(ptr, 2, (short)channels);
        Marshal.WriteInt32(ptr, 4, sampleRate);
        Marshal.WriteInt32(ptr, 8, avgBytesPerSec);
        Marshal.WriteInt16(ptr, 12, blockAlign);
        Marshal.WriteInt16(ptr, 14, 16);
        Marshal.WriteInt16(ptr, 16, 0);
        return ptr;
    }

    private static byte[] ConvertTo48kStereoPcm16(IntPtr srcPtr, int srcFrames, MixFormat fmt, bool silent)
    {
        var outFrames = fmt.SampleRate == 48_000
            ? srcFrames
            : Math.Max(1, (int)Math.Round(srcFrames * 48_000.0 / fmt.SampleRate));
        var output = new byte[outFrames * 4];
        if (silent || srcFrames <= 0) return output;

        var srcBytes = srcFrames * fmt.Channels * (fmt.BitsPerSample / 8);
        var raw = new byte[srcBytes];
        Marshal.Copy(srcPtr, raw, 0, srcBytes);

        for (var i = 0; i < outFrames; i++)
        {
            var srcIdx = fmt.SampleRate == 48_000 ? i : Math.Min(srcFrames - 1, (int)((long)i * srcFrames / outFrames));
            var (l, r) = ReadStereoSample(raw, srcIdx, fmt);
            var dst = i * 4;
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(dst, 2), l);
            BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(dst + 2, 2), r);
        }
        return output;
    }

    private static (short Left, short Right) ReadStereoSample(byte[] raw, int frameIdx, MixFormat fmt)
    {
        var bytesPerSample = fmt.BitsPerSample / 8;
        var baseOffset = frameIdx * fmt.Channels * bytesPerSample;

        static short FloatToPcm16(float f)
        {
            var clamped = Math.Clamp(f, -1f, 1f);
            return (short)(clamped * 32767f);
        }

        if (fmt.IsFloat && fmt.BitsPerSample == 32)
        {
            var l = BinaryPrimitives.ReadSingleLittleEndian(raw.AsSpan(baseOffset, 4));
            var r = fmt.Channels > 1 ? BinaryPrimitives.ReadSingleLittleEndian(raw.AsSpan(baseOffset + 4, 4)) : l;
            return (FloatToPcm16(l), FloatToPcm16(r));
        }

        if (fmt.BitsPerSample == 16)
        {
            var l = BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(baseOffset, 2));
            var r = fmt.Channels > 1 ? BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(baseOffset + 2, 2)) : l;
            return (l, r);
        }

        return (0, 0);
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint numFramesRequested, out IntPtr ppData);
        [PreserveSig] int ReleaseBuffer(uint numFramesWritten, uint dwFlags);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int GetChannelCount(out uint pnChannelCount);
        [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, IntPtr pguidEventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, IntPtr pguidEventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
        [PreserveSig] int SetChannelVolumeLevel(uint nChannel, float fLevelDB, IntPtr pguidEventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, IntPtr pguidEventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, IntPtr pguidEventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    internal sealed class EndpointMuteScope : IDisposable
    {
        private readonly Action<string>? _log;
        private readonly bool _wasMuted;
        private readonly bool _applied;
        private int _disposed;

        private EndpointMuteScope(bool wasMuted, bool applied, Action<string>? log)
        {
            _wasMuted = wasMuted;
            _applied = applied;
            _log = log;
        }

        public static EndpointMuteScope TryMuteDefaultRender(Action<string>? log = null)
        {
            try
            {
                var wasMuted = GetDefaultRenderMute();
                if (!wasMuted)
                {
                    SetDefaultRenderMute(true);
                    log?.Invoke("[Audio] Muted PC speakers while streaming via Process Loopback.");
                    return new EndpointMuteScope(wasMuted: false, applied: true, log);
                }
                return new EndpointMuteScope(wasMuted: true, applied: false, log);
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Audio] Could not mute PC speakers during streaming: {ex.Message}");
                return new EndpointMuteScope(wasMuted: false, applied: false, log);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (!_applied) return;
            try
            {
                SetDefaultRenderMute(_wasMuted);
                _log?.Invoke($"[Audio] Restored PC speaker mute state (muted={_wasMuted}).");
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[Audio] Could not restore PC speaker mute state: {ex.Message}");
            }
        }

        private static bool GetDefaultRenderMute()
        {
            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            object? volObj = null;
            try
            {
                var enumType = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator, throwOnError: true)!;
                enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
                Marshal.ThrowExceptionForHR(enumerator.GetDefaultAudioEndpoint(EDataFlowRender, ERoleConsole, out device));
                var iid = IidIAudioEndpointVolume;
                Marshal.ThrowExceptionForHR(device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out volObj));
                var vol = (IAudioEndpointVolume)volObj;
                Marshal.ThrowExceptionForHR(vol.GetMute(out var muted));
                return muted;
            }
            finally
            {
                if (volObj is not null) Marshal.ReleaseComObject(volObj);
                if (device is not null) Marshal.ReleaseComObject(device);
                if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
            }
        }

        private static void SetDefaultRenderMute(bool muted)
        {
            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            object? volObj = null;
            try
            {
                var enumType = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator, throwOnError: true)!;
                enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
                Marshal.ThrowExceptionForHR(enumerator.GetDefaultAudioEndpoint(EDataFlowRender, ERoleConsole, out device));
                var iid = IidIAudioEndpointVolume;
                Marshal.ThrowExceptionForHR(device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out volObj));
                var vol = (IAudioEndpointVolume)volObj;
                Marshal.ThrowExceptionForHR(vol.SetMute(muted, IntPtr.Zero));
            }
            finally
            {
                if (volObj is not null) Marshal.ReleaseComObject(volObj);
                if (device is not null) Marshal.ReleaseComObject(device);
                if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
            }
        }
    }
}
