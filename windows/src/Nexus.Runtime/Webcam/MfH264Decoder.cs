using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;

namespace Nexus.Runtime.Webcam;

public readonly record struct DecodedNv12Frame(
    int Width,
    int Height,
    int StrideBytes,
    int PayloadBytes,
    long TimestampHns);

/// <summary>
/// H.264 Annex-B to tight NV12 decoder wrapper backed by <c>Nexus.H264Decoder.dll</c> when
/// installed and an in-process Windows Media Foundation COM fallback (<c>CLSID_CMSH264DecoderMFT</c>)
/// so Windows desktop preview and streaming work even when native build artifacts are absent.
/// </summary>
public sealed class MfH264Decoder : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeDecodedFrameInfo
    {
        public uint Width;
        public uint Height;
        public uint StrideBytes;
        public uint PayloadBytes;
        public long TimestampHns;
    }

    [DllImport("Nexus.H264Decoder.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nexus_h264_decoder_create();

    [DllImport("Nexus.H264Decoder.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nexus_h264_decoder_decode(
        IntPtr handle,
        byte[] annexBData,
        uint annexBSize,
        long timestampHns,
        byte[] outNv12,
        uint outCapacityBytes,
        out NativeDecodedFrameInfo outInfo);

    [DllImport("Nexus.H264Decoder.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void nexus_h264_decoder_reset(IntPtr handle);

    [DllImport("Nexus.H264Decoder.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void nexus_h264_decoder_destroy(IntPtr handle);

    private static readonly object LoadLock = new();
    private static bool s_resolved;

    private readonly object _gate = new();
    private IntPtr _handle;
    private ManagedMfH264Decoder? _managedFallback;
    private bool _disposed;

    public bool IsUsingManagedFallback => _managedFallback is not null;

    public bool IsAvailable
    {
        get
        {
            lock (_gate)
            {
                return !_disposed && (_handle != IntPtr.Zero || _managedFallback?.IsAvailable == true);
            }
        }
    }

    public static bool TryEnsureNativeLibraryLoaded()
    {
        lock (LoadLock)
        {
            if (s_resolved) return true;
            var candidates = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "Nexus.H264Decoder.dll"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Nexus", "VirtualCamera", "Nexus.H264Decoder.dll"),
                Path.Combine(Environment.CurrentDirectory, "windows", "src", "Nexus.VirtualCamera", "build", "Release", "Nexus.H264Decoder.dll"),
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Nexus.VirtualCamera", "build", "Release", "Nexus.H264Decoder.dll")),
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "src", "Nexus.VirtualCamera", "build", "Release", "Nexus.H264Decoder.dll"))
            };

            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out _))
                {
                    s_resolved = true;
                    return true;
                }
            }
            if (NativeLibrary.TryLoad("Nexus.H264Decoder.dll", out _))
            {
                s_resolved = true;
                return true;
            }
            return false;
        }
    }

    public MfH264Decoder()
    {
        if (TryEnsureNativeLibraryLoaded())
        {
            try
            {
                _handle = nexus_h264_decoder_create();
            }
            catch (DllNotFoundException)
            {
                _handle = IntPtr.Zero;
            }
        }

        if (_handle == IntPtr.Zero && OperatingSystem.IsWindows())
        {
            var managed = new ManagedMfH264Decoder();
            if (managed.IsAvailable)
            {
                _managedFallback = managed;
            }
            else
            {
                managed.Dispose();
            }
        }
    }

    /// <summary>
    /// Decodes an Annex B H.264 access unit into tight NV12 bytes.
    /// Returns:
    ///   1 = frame decoded (frame populated)
    ///   0 = accepted, need more input
    ///  -1 = decode error
    ///  -2 = output buffer too small (frame.PayloadBytes indicates required size)
    /// </summary>
    public int Decode(
        byte[] annexBData,
        int length,
        long timestampHns,
        byte[] outputNv12,
        out DecodedNv12Frame frame)
    {
        frame = default;
        if (length <= 0 || length > annexBData.Length || outputNv12.Length == 0)
        {
            return -1;
        }

        lock (_gate)
        {
            if (_disposed) return -1;
            if (_managedFallback is not null)
            {
                return _managedFallback.Decode(annexBData, length, timestampHns, outputNv12, out frame);
            }
            if (_handle == IntPtr.Zero) return -1;

            var rc = nexus_h264_decoder_decode(
                _handle,
                annexBData,
                (uint)length,
                timestampHns,
                outputNv12,
                (uint)outputNv12.Length,
                out var info);
            if (rc == 1 || rc == -2)
            {
                frame = new DecodedNv12Frame(
                    (int)info.Width,
                    (int)info.Height,
                    (int)info.StrideBytes,
                    (int)info.PayloadBytes,
                    info.TimestampHns);
            }
            return rc;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_managedFallback is not null)
            {
                _managedFallback.Reset();
                return;
            }
            if (_handle == IntPtr.Zero) return;
            nexus_h264_decoder_reset(_handle);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_handle != IntPtr.Zero)
            {
                nexus_h264_decoder_destroy(_handle);
                _handle = IntPtr.Zero;
            }
            _managedFallback?.Dispose();
            _managedFallback = null;
        }
    }

    /// <summary>
    /// Built-in Windows Media Foundation COM interop fallback mirroring <c>NexusH264Decoder.cpp</c>
    /// via OS-bundled <c>mfplat.dll</c> and <c>CLSID_CMSH264DecoderMFT</c>.
    /// </summary>
    private sealed class ManagedMfH264Decoder : IDisposable
    {
        private const uint MaxSupportedWidth = 2560;
        private const uint MaxSupportedHeight = 2560;
        private const uint MaxAnnexBInputBytes = 2 * 1024 * 1024;
        private const int MaxDrainIterations = 8;

        private const uint MfVersion = 0x00020070;
        private const int S_OK = 0;
        private const int S_FALSE = 1;
        private const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);
        private const int MF_E_NOTACCEPTING = unchecked((int)0xC00D36B5);
        private const int MF_E_NO_MORE_TYPES = unchecked((int)0xC00D36B9);
        private const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
        private const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);

        private const uint MFT_MESSAGE_COMMAND_FLUSH = 0x0;
        private const uint MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000;
        private const uint MFT_MESSAGE_NOTIFY_END_OF_STREAM = 0x10000002;
        private const uint MFT_MESSAGE_NOTIFY_START_OF_STREAM = 0x10000003;
        private const uint MFT_OUTPUT_STREAM_PROVIDES_SAMPLES = 0x100;

        private static readonly Guid ClsidCMSH264DecoderMft = new("62ce7e72-4c71-4d20-b15d-452831a87d9d");
        private static readonly Guid IidIMFTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
        private static readonly Guid CodecApiAvLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
        private static readonly Guid MfMediaTypeVideo = new("73646976-0000-0010-8000-00aa00389b71");
        private static readonly Guid MfVideoFormatH264 = new("34363248-0000-0010-8000-00aa00389b71");
        private static readonly Guid MfVideoFormatNv12 = new("3231564e-0000-0010-8000-00aa00389b71");
        private static readonly Guid MfMtMajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        private static readonly Guid MfMtSubtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        private static readonly Guid MfMtFrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
        private static readonly Guid MfMtMinimumDisplayAperture = new("d7388766-18fe-48c6-a177-ee894867c8c4");
        private static readonly Guid MfMtDefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
        private static readonly Guid MfMtSampleSize = new("dad3ab78-1990-408b-bce2-eba673dacc10");

        private readonly bool _coInitializedOnCtor;
        private readonly int _initThreadId;
        private bool _mfStarted;
        private IMfTransform? _decoder;
        private uint _outputWidth;
        private uint _outputHeight;
        private uint _rawFrameHeight;
        private uint _outputStride;
        private uint _outputSampleSize;
        private MftOutputDataBuffer _outBuffer;
        private bool _disposed;

        public bool IsAvailable => !_disposed && _mfStarted && _decoder is not null;

        public ManagedMfH264Decoder()
        {
            _initThreadId = Environment.CurrentManagedThreadId;
            int hrCo = CoInitializeEx(IntPtr.Zero, 0);
            _coInitializedOnCtor = hrCo == S_OK || hrCo == S_FALSE;
            if (hrCo < 0 && hrCo != RPC_E_CHANGED_MODE)
            {
                return;
            }

            if (MFStartup(MfVersion, 0) < 0)
            {
                CleanupStartup();
                return;
            }
            _mfStarted = true;

            if (!CreateAndConfigureDecoder())
            {
                ReleaseDecoder();
                CleanupStartup();
            }
        }

        public void Reset()
        {
            if (_disposed || _decoder is null) return;
            _decoder.ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, IntPtr.Zero);
            _decoder.ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, IntPtr.Zero);
            _decoder.ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, IntPtr.Zero);
            _outputWidth = 0;
            _outputHeight = 0;
            _rawFrameHeight = 0;
            _outputStride = 0;
            _outputSampleSize = 0;
        }

        public int Decode(
            byte[] annexBData,
            int annexBSize,
            long timestampHns,
            byte[] outNv12,
            out DecodedNv12Frame outInfo)
        {
            outInfo = default;
            if (_disposed || !_mfStarted || annexBSize <= 0 || (uint)annexBSize > MaxAnnexBInputBytes || annexBSize > annexBData.Length || outNv12.Length == 0)
            {
                return -1;
            }

            if (_decoder is null && !CreateAndConfigureDecoder())
            {
                return -1;
            }

            IMfSample? inputSample = null;
            IMfMediaBuffer? inputBuffer = null;
            try
            {
                if (MFCreateSample(out inputSample) < 0 || inputSample is null) return -1;
                if (MFCreateMemoryBuffer((uint)annexBSize, out inputBuffer) < 0 || inputBuffer is null) return -1;
                if (inputBuffer.Lock(out var ptr, out _, out _) < 0 || ptr == IntPtr.Zero) return -1;
                try
                {
                    Marshal.Copy(annexBData, 0, ptr, annexBSize);
                }
                finally
                {
                    inputBuffer.Unlock();
                }

                inputBuffer.SetCurrentLength((uint)annexBSize);
                inputSample.AddBuffer(inputBuffer);
                inputSample.SetSampleTime(timestampHns);

                bool gotOutput = false;
                int hr = _decoder!.ProcessInput(0, inputSample, 0);
                if (hr == MF_E_NOTACCEPTING)
                {
                    int preDrain = DrainOutput(outNv12, out outInfo, ref gotOutput);
                    if (preDrain == -2) return -2;
                    hr = _decoder.ProcessInput(0, inputSample, 0);
                }

                if (hr < 0)
                {
                    ReleaseDecoder();
                    if (!CreateAndConfigureDecoder()) return -1;
                    hr = _decoder!.ProcessInput(0, inputSample, 0);
                    if (hr < 0) return -1;
                }

                int drainRc = DrainOutput(outNv12, out outInfo, ref gotOutput);
                if (drainRc == -2) return -2;
                if (gotOutput) return 1;
                return drainRc < 0 ? -1 : 0;
            }
            finally
            {
                ReleaseCom(inputBuffer);
                ReleaseCom(inputSample);
            }
        }

        private int DrainOutput(byte[] outNv12, out DecodedNv12Frame outInfo, ref bool gotOutput)
        {
            outInfo = default;
            var decoder = _decoder;
            if (decoder is null) return -1;

            for (int iter = 0; iter < MaxDrainIterations; iter++)
            {
                if (decoder.GetOutputStreamInfo(0, out var streamInfo) < 0) return -1;
                bool mftProvides = (streamInfo.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) != 0;

                IMfSample? callerSample = null;
                IMfMediaBuffer? callerBuffer = null;
                IMfSample? producedSample = null;
                IntPtr callerSamplePtr = IntPtr.Zero;

                try
                {
                    _outBuffer.dwStreamID = 0;
                    _outBuffer.dwStatus = 0;
                    _outBuffer.pEvents = IntPtr.Zero;
                    _outBuffer.pSample = IntPtr.Zero;

                    if (!mftProvides)
                    {
                        if (MFCreateSample(out callerSample) < 0 || callerSample is null) return -1;
                        uint allocSize = Math.Max(streamInfo.cbSize, _outputSampleSize);
                        if (allocSize == 0) allocSize = MaxSupportedWidth * MaxSupportedHeight * 3 / 2;
                        if (MFCreateMemoryBuffer(allocSize, out callerBuffer) < 0 || callerBuffer is null) return -1;
                        callerSample.AddBuffer(callerBuffer);
                        callerSamplePtr = Marshal.GetIUnknownForObject(callerSample);
                        _outBuffer.pSample = callerSamplePtr;
                    }

                    int hr = decoder.ProcessOutput(0, 1, ref _outBuffer, out _);

                    if (_outBuffer.pEvents != IntPtr.Zero)
                    {
                        Marshal.Release(_outBuffer.pEvents);
                        _outBuffer.pEvents = IntPtr.Zero;
                    }

                    if (mftProvides)
                    {
                        if (_outBuffer.pSample != IntPtr.Zero)
                        {
                            producedSample = (IMfSample)Marshal.GetObjectForIUnknown(_outBuffer.pSample);
                            Marshal.Release(_outBuffer.pSample);
                            _outBuffer.pSample = IntPtr.Zero;
                        }
                    }
                    else
                    {
                        producedSample = callerSample;
                    }

                    if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) return 0;
                    if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
                    {
                        if (!ConfigureNv12OutputType()) return -1;
                        continue;
                    }
                    if (hr < 0) return -1;
                    if (producedSample is null) continue;

                    if (decoder.GetOutputCurrentType(0, out var curType) >= 0 && curType is not null)
                    {
                        try { UpdateOutputMetrics(curType); }
                        finally { ReleaseCom(curType); }
                    }

                    uint w = _outputWidth & ~1u;
                    uint h = _outputHeight & ~1u;
                    if (w == 0 || h == 0 || w > MaxSupportedWidth || h > MaxSupportedHeight) continue;

                    uint tightPayloadBytes = w * h * 3 / 2;
                    if ((uint)outNv12.Length < tightPayloadBytes)
                    {
                        outInfo = new DecodedNv12Frame((int)w, (int)h, (int)w, (int)tightPayloadBytes, 0);
                        return -2;
                    }

                    if (CopySampleToTightNv12(producedSample, w, h, outNv12))
                    {
                        producedSample.GetSampleTime(out long sampleTs);
                        outInfo = new DecodedNv12Frame((int)w, (int)h, (int)w, (int)tightPayloadBytes, sampleTs);
                        gotOutput = true;
                    }
                }
                finally
                {
                    if (callerSamplePtr != IntPtr.Zero) Marshal.Release(callerSamplePtr);
                    if (mftProvides) ReleaseCom(producedSample);
                    ReleaseCom(callerBuffer);
                    ReleaseCom(callerSample);
                }
            }
            return 0;
        }

        private bool CreateAndConfigureDecoder()
        {
            var clsid = ClsidCMSH264DecoderMft;
            var iid = IidIMFTransform;
            var hr = CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out var obj);
            if (hr < 0 || obj is not IMfTransform mft)
            {
                if (obj is not null) Marshal.ReleaseComObject(obj);
                return false;
            }

            IMfMediaType? inputType = null;
            try
            {
                if (mft.GetAttributes(out var attrs) >= 0 && attrs is not null)
                {
                    try
                    {
                        var lowLatency = CodecApiAvLowLatencyMode;
                        attrs.SetUINT32(ref lowLatency, 1);
                    }
                    finally { ReleaseCom(attrs); }
                }

                if (MFCreateMediaType(out inputType) < 0 || inputType is null)
                {
                    ReleaseCom(mft);
                    return false;
                }

                var mtMajor = MfMtMajorType;
                var vidMajor = MfMediaTypeVideo;
                var mtSub = MfMtSubtype;
                var h264 = MfVideoFormatH264;
                if (inputType.SetGUID(ref mtMajor, ref vidMajor) < 0 ||
                    inputType.SetGUID(ref mtSub, ref h264) < 0 ||
                    mft.SetInputType(0, inputType, 0) < 0)
                {
                    ReleaseCom(mft);
                    return false;
                }

                _decoder = mft;
                if (!ConfigureNv12OutputType())
                {
                    ReleaseDecoder();
                    return false;
                }

                mft.ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, IntPtr.Zero);
                mft.ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, IntPtr.Zero);
                return true;
            }
            finally
            {
                ReleaseCom(inputType);
            }
        }

        private bool ConfigureNv12OutputType()
        {
            var decoder = _decoder;
            if (decoder is null) return false;

            bool selected = false;
            var mtSub = MfMtSubtype;
            for (uint idx = 0; ; idx++)
            {
                int hr = decoder.GetOutputAvailableType(0, idx, out var candidate);
                if (hr == MF_E_NO_MORE_TYPES || hr < 0 || candidate is null)
                {
                    ReleaseCom(candidate);
                    break;
                }

                try
                {
                    if (candidate.GetGUID(ref mtSub, out var sub) >= 0 && sub == MfVideoFormatNv12)
                    {
                        if (decoder.SetOutputType(0, candidate, 0) >= 0)
                        {
                            UpdateOutputMetrics(candidate);
                            selected = true;
                            break;
                        }
                    }
                }
                finally
                {
                    ReleaseCom(candidate);
                }
            }
            if (!selected) return false;

            if (decoder.GetOutputStreamInfo(0, out var streamInfo) >= 0 && streamInfo.cbSize > _outputSampleSize)
            {
                _outputSampleSize = streamInfo.cbSize;
            }
            return true;
        }

        private void UpdateOutputMetrics(IMfMediaType mediaType)
        {
            var mtSize = MfMtFrameSize;
            if (mediaType.GetUINT64(ref mtSize, out ulong packedSize) >= 0)
            {
                uint w = (uint)(packedSize >> 32);
                uint h = (uint)(packedSize & 0xFFFF_FFFFu);
                _rawFrameHeight = h;
                var areaBuf = new byte[16];
                var mtAperture = MfMtMinimumDisplayAperture;
                if (mediaType.GetBlob(ref mtAperture, areaBuf, 16, out uint blobSize) >= 0 && blobSize == 16)
                {
                    int cx = BinaryPrimitives.ReadInt32LittleEndian(areaBuf.AsSpan(8, 4));
                    int cy = BinaryPrimitives.ReadInt32LittleEndian(areaBuf.AsSpan(12, 4));
                    if (cx > 0 && cy > 0)
                    {
                        w = (uint)cx;
                        h = (uint)cy;
                    }
                }
                _outputWidth = w;
                _outputHeight = h;
            }

            var mtStride = MfMtDefaultStride;
            if (mediaType.GetUINT32(ref mtStride, out uint rawStride) >= 0 && rawStride != 0)
            {
                int signed = unchecked((int)rawStride);
                _outputStride = (uint)(signed > 0 ? signed : -signed);
            }
            else
            {
                _outputStride = _outputWidth;
            }

            var mtSampleSize = MfMtSampleSize;
            if (mediaType.GetUINT32(ref mtSampleSize, out uint sampleSize) >= 0 && sampleSize > 0)
            {
                _outputSampleSize = sampleSize;
            }
            else if (_outputWidth > 0 && _outputHeight > 0)
            {
                _outputSampleSize = _outputStride * _outputHeight * 3 / 2;
            }
        }

        private bool CopySampleToTightNv12(IMfSample sample, uint width, uint height, byte[] dst)
        {
            if (sample.ConvertToContiguousBuffer(out var buf) < 0 || buf is null) return false;
            try
            {
                if (buf is IMf2DBuffer buf2D)
                {
                    if (buf2D.Lock2D(out var scanline0, out int pitch) >= 0 && scanline0 != IntPtr.Zero && pitch > 0)
                    {
                        try
                        {
                            uint sliceHeight2d = (_rawFrameHeight >= height && _rawFrameHeight <= height + 64u)
                                ? _rawFrameHeight
                                : height;
                            return CopyPlanes(scanline0, (uint)pitch, 0, sliceHeight2d, width, height, dst);
                        }
                        finally
                        {
                            buf2D.Unlock2D();
                        }
                    }
                }

                if (buf.Lock(out var dataPtr, out _, out uint curLen) < 0 || dataPtr == IntPtr.Zero) return false;
                try
                {
                    uint srcStride = _outputStride >= width ? _outputStride : width;
                    uint sliceHeight = height;
                    if (srcStride > 0 && curLen >= srcStride * height * 3 / 2)
                    {
                        uint inferred = (curLen * 2u) / (srcStride * 3u);
                        if (inferred >= height && inferred <= height + 64u)
                        {
                            sliceHeight = inferred;
                        }
                    }
                    return CopyPlanes(dataPtr, srcStride, curLen, sliceHeight, width, height, dst);
                }
                finally
                {
                    buf.Unlock();
                }
            }
            finally
            {
                ReleaseCom(buf);
            }
        }

        private static bool CopyPlanes(
            IntPtr src,
            uint srcStride,
            uint totalBytes,
            uint sliceHeight,
            uint width,
            uint height,
            byte[] dst)
        {
            if (srcStride < width) return false;
            long yPlaneOffset = (long)srcStride * sliceHeight;
            long needed = yPlaneOffset + (long)srcStride * (height / 2);
            if (totalBytes > 0 && totalBytes < needed)
            {
                long tightOffset = (long)srcStride * height;
                if (totalBytes < tightOffset + (long)srcStride * (height / 2)) return false;
                sliceHeight = height;
                yPlaneOffset = tightOffset;
            }

            int dstOffset = 0;
            int w = (int)width;
            int h = (int)height;
            int stride = (int)srcStride;

            for (int y = 0; y < h; y++)
            {
                Marshal.Copy(src + (nint)y * stride, dst, dstOffset, w);
                dstOffset += w;
            }

            int uvRows = h / 2;
            for (int r = 0; r < uvRows; r++)
            {
                Marshal.Copy(src + (nint)(yPlaneOffset + (long)r * stride), dst, dstOffset, w);
                dstOffset += w;
            }
            return true;
        }

        private void ReleaseDecoder()
        {
            if (_decoder is not null)
            {
                try { _decoder.ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, IntPtr.Zero); } catch { }
                ReleaseCom(_decoder);
                _decoder = null;
            }
            _outputWidth = 0;
            _outputHeight = 0;
            _rawFrameHeight = 0;
            _outputStride = 0;
            _outputSampleSize = 0;
        }

        private void CleanupStartup()
        {
            if (_mfStarted)
            {
                try { MFShutdown(); } catch { }
                _mfStarted = false;
            }
            if (_coInitializedOnCtor && Environment.CurrentManagedThreadId == _initThreadId)
            {
                try { CoUninitialize(); } catch { }
            }
        }

        private static void ReleaseCom(object? comObj)
        {
            if (comObj is not null && Marshal.IsComObject(comObj))
            {
                try { Marshal.ReleaseComObject(comObj); } catch { }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseDecoder();
            CleanupStartup();
        }

        [DllImport("ole32.dll")]
        private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

        [DllImport("ole32.dll")]
        private static extern void CoUninitialize();

        [DllImport("ole32.dll")]
        private static extern int CoCreateInstance(
            [In] ref Guid rclsid,
            IntPtr pUnkOuter,
            uint dwClsContext,
            [In] ref Guid riid,
            [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);

        [DllImport("mfplat.dll")]
        private static extern int MFStartup(uint version, uint dwFlags);

        [DllImport("mfplat.dll")]
        private static extern int MFShutdown();

        [DllImport("mfplat.dll")]
        private static extern int MFCreateMediaType([MarshalAs(UnmanagedType.Interface)] out IMfMediaType? ppMFType);

        [DllImport("mfplat.dll")]
        private static extern int MFCreateSample([MarshalAs(UnmanagedType.Interface)] out IMfSample? ppIMFSample);

        [DllImport("mfplat.dll")]
        private static extern int MFCreateMemoryBuffer(uint cbMaxLength, [MarshalAs(UnmanagedType.Interface)] out IMfMediaBuffer? ppBuffer);

        [StructLayout(LayoutKind.Sequential)]
        private struct MftOutputStreamInfo
        {
            public uint dwFlags;
            public uint cbSize;
            public uint cbAlignment;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MftOutputDataBuffer
        {
            public uint dwStreamID;
            public IntPtr pSample;
            public uint dwStatus;
            public IntPtr pEvents;
        }

        [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMfAttributes
        {
            [PreserveSig] int GetItem([In] ref Guid guidKey, IntPtr pValue);
            [PreserveSig] int GetItemType([In] ref Guid guidKey, out int pType);
            [PreserveSig] int CompareItem([In] ref Guid guidKey, IntPtr value, out int pbResult);
            [PreserveSig] int Compare(IntPtr pTheirs, int matchType, out int pbResult);
            [PreserveSig] int GetUINT32([In] ref Guid guidKey, out uint punValue);
            [PreserveSig] int GetUINT64([In] ref Guid guidKey, out ulong punValue);
            [PreserveSig] int GetDouble([In] ref Guid guidKey, out double pfValue);
            [PreserveSig] int GetGUID([In] ref Guid guidKey, out Guid pguidValue);
            [PreserveSig] int GetStringLength([In] ref Guid guidKey, out uint pcchLength);
            [PreserveSig] int GetString([In] ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
            [PreserveSig] int GetAllocatedString([In] ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
            [PreserveSig] int GetBlobSize([In] ref Guid guidKey, out uint pcbBlobSize);
            [PreserveSig] int GetBlob([In] ref Guid guidKey, [Out, MarshalAs(UnmanagedType.LPArray)] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
            [PreserveSig] int GetAllocatedBlob([In] ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
            [PreserveSig] int GetUnknown([In] ref Guid guidKey, [In] ref Guid riid, out IntPtr ppv);
            [PreserveSig] int SetItem([In] ref Guid guidKey, IntPtr value);
            [PreserveSig] int DeleteItem([In] ref Guid guidKey);
            [PreserveSig] int DeleteAllItems();
            [PreserveSig] int SetUINT32([In] ref Guid guidKey, uint unValue);
            [PreserveSig] int SetUINT64([In] ref Guid guidKey, ulong unValue);
            [PreserveSig] int SetDouble([In] ref Guid guidKey, double fValue);
            [PreserveSig] int SetGUID([In] ref Guid guidKey, [In] ref Guid guidValue);
            [PreserveSig] int SetString([In] ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
            [PreserveSig] int SetBlob([In] ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
            [PreserveSig] int SetUnknown([In] ref Guid guidKey, IntPtr pUnknown);
            [PreserveSig] int LockStore();
            [PreserveSig] int UnlockStore();
            [PreserveSig] int GetCount(out uint pcItems);
            [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
            [PreserveSig] int CopyAllItems(IntPtr pDest);
        }

        [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMfMediaType
        {
            [PreserveSig] int GetItem([In] ref Guid guidKey, IntPtr pValue);
            [PreserveSig] int GetItemType([In] ref Guid guidKey, out int pType);
            [PreserveSig] int CompareItem([In] ref Guid guidKey, IntPtr value, out int pbResult);
            [PreserveSig] int Compare(IntPtr pTheirs, int matchType, out int pbResult);
            [PreserveSig] int GetUINT32([In] ref Guid guidKey, out uint punValue);
            [PreserveSig] int GetUINT64([In] ref Guid guidKey, out ulong punValue);
            [PreserveSig] int GetDouble([In] ref Guid guidKey, out double pfValue);
            [PreserveSig] int GetGUID([In] ref Guid guidKey, out Guid pguidValue);
            [PreserveSig] int GetStringLength([In] ref Guid guidKey, out uint pcchLength);
            [PreserveSig] int GetString([In] ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
            [PreserveSig] int GetAllocatedString([In] ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
            [PreserveSig] int GetBlobSize([In] ref Guid guidKey, out uint pcbBlobSize);
            [PreserveSig] int GetBlob([In] ref Guid guidKey, [Out, MarshalAs(UnmanagedType.LPArray)] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
            [PreserveSig] int GetAllocatedBlob([In] ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
            [PreserveSig] int GetUnknown([In] ref Guid guidKey, [In] ref Guid riid, out IntPtr ppv);
            [PreserveSig] int SetItem([In] ref Guid guidKey, IntPtr value);
            [PreserveSig] int DeleteItem([In] ref Guid guidKey);
            [PreserveSig] int DeleteAllItems();
            [PreserveSig] int SetUINT32([In] ref Guid guidKey, uint unValue);
            [PreserveSig] int SetUINT64([In] ref Guid guidKey, ulong unValue);
            [PreserveSig] int SetDouble([In] ref Guid guidKey, double fValue);
            [PreserveSig] int SetGUID([In] ref Guid guidKey, [In] ref Guid guidValue);
            [PreserveSig] int SetString([In] ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
            [PreserveSig] int SetBlob([In] ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
            [PreserveSig] int SetUnknown([In] ref Guid guidKey, IntPtr pUnknown);
            [PreserveSig] int LockStore();
            [PreserveSig] int UnlockStore();
            [PreserveSig] int GetCount(out uint pcItems);
            [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
            [PreserveSig] int CopyAllItems(IntPtr pDest);

            [PreserveSig] int GetMajorType(out Guid pguidMajorType);
            [PreserveSig] int IsCompressedFormat(out int pfCompressed);
            [PreserveSig] int IsEqual([MarshalAs(UnmanagedType.Interface)] IMfMediaType pIMediaType, out uint pdwFlags);
            [PreserveSig] int GetRepresentation(Guid guidRepresentation, out IntPtr ppvRepresentation);
            [PreserveSig] int FreeRepresentation(Guid guidRepresentation, IntPtr pvRepresentation);
        }

        [ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMfMediaBuffer
        {
            [PreserveSig] int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
            [PreserveSig] int Unlock();
            [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
            [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
            [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
        }

        [ComImport, Guid("7dc9d5f9-9ed9-44ec-9bbf-0600bb589fbb"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMf2DBuffer
        {
            [PreserveSig] int Lock2D(out IntPtr ppbScanline0, out int plPitch);
            [PreserveSig] int Unlock2D();
            [PreserveSig] int GetScanline0AndPitch(out IntPtr pbScanline0, out int plPitch);
            [PreserveSig] int IsContiguousFormat(out int pfIsContiguous);
            [PreserveSig] int GetContiguousLength(out uint pcbLength);
            [PreserveSig] int ContiguousCopyTo(IntPtr pbDestBuffer, uint cbDestBuffer);
            [PreserveSig] int ContiguousCopyFrom(IntPtr pbSrcBuffer, uint cbSrcBuffer);
        }

        [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMfSample
        {
            [PreserveSig] int GetItem([In] ref Guid guidKey, IntPtr pValue);
            [PreserveSig] int GetItemType([In] ref Guid guidKey, out int pType);
            [PreserveSig] int CompareItem([In] ref Guid guidKey, IntPtr value, out int pbResult);
            [PreserveSig] int Compare(IntPtr pTheirs, int matchType, out int pbResult);
            [PreserveSig] int GetUINT32([In] ref Guid guidKey, out uint punValue);
            [PreserveSig] int GetUINT64([In] ref Guid guidKey, out ulong punValue);
            [PreserveSig] int GetDouble([In] ref Guid guidKey, out double pfValue);
            [PreserveSig] int GetGUID([In] ref Guid guidKey, out Guid pguidValue);
            [PreserveSig] int GetStringLength([In] ref Guid guidKey, out uint pcchLength);
            [PreserveSig] int GetString([In] ref Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
            [PreserveSig] int GetAllocatedString([In] ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
            [PreserveSig] int GetBlobSize([In] ref Guid guidKey, out uint pcbBlobSize);
            [PreserveSig] int GetBlob([In] ref Guid guidKey, [Out, MarshalAs(UnmanagedType.LPArray)] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
            [PreserveSig] int GetAllocatedBlob([In] ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
            [PreserveSig] int GetUnknown([In] ref Guid guidKey, [In] ref Guid riid, out IntPtr ppv);
            [PreserveSig] int SetItem([In] ref Guid guidKey, IntPtr value);
            [PreserveSig] int DeleteItem([In] ref Guid guidKey);
            [PreserveSig] int DeleteAllItems();
            [PreserveSig] int SetUINT32([In] ref Guid guidKey, uint unValue);
            [PreserveSig] int SetUINT64([In] ref Guid guidKey, ulong unValue);
            [PreserveSig] int SetDouble([In] ref Guid guidKey, double fValue);
            [PreserveSig] int SetGUID([In] ref Guid guidKey, [In] ref Guid guidValue);
            [PreserveSig] int SetString([In] ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
            [PreserveSig] int SetBlob([In] ref Guid guidKey, IntPtr pBuf, uint cbBufSize);
            [PreserveSig] int SetUnknown([In] ref Guid guidKey, IntPtr pUnknown);
            [PreserveSig] int LockStore();
            [PreserveSig] int UnlockStore();
            [PreserveSig] int GetCount(out uint pcItems);
            [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
            [PreserveSig] int CopyAllItems(IntPtr pDest);

            [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
            [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
            [PreserveSig] int GetSampleTime(out long phnsSampleTime);
            [PreserveSig] int SetSampleTime(long hnsSampleTime);
            [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
            [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
            [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
            [PreserveSig] int GetBufferByIndex(uint dwIndex, [MarshalAs(UnmanagedType.Interface)] out IMfMediaBuffer? ppBuffer);
            [PreserveSig] int ConvertToContiguousBuffer([MarshalAs(UnmanagedType.Interface)] out IMfMediaBuffer? ppBuffer);
            [PreserveSig] int AddBuffer([MarshalAs(UnmanagedType.Interface)] IMfMediaBuffer pBuffer);
            [PreserveSig] int RemoveBufferByIndex(uint dwIndex);
            [PreserveSig] int RemoveAllBuffers();
            [PreserveSig] int GetTotalLength(out uint pcbTotalLength);
            [PreserveSig] int CopyToBuffer([MarshalAs(UnmanagedType.Interface)] IMfMediaBuffer pBuffer);
        }

        [ComImport, Guid("bf94c121-5b05-4e6f-8000-ba598961414d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMfTransform
        {
            [PreserveSig] int GetStreamLimits(out uint inputMin, out uint inputMax, out uint outputMin, out uint outputMax);
            [PreserveSig] int GetStreamCount(out uint inputs, out uint outputs);
            [PreserveSig] int GetStreamIDs(uint inputSize, IntPtr inputs, uint outputSize, IntPtr outputs);
            [PreserveSig] int GetInputStreamInfo(uint id, IntPtr info);
            [PreserveSig] int GetOutputStreamInfo(uint id, out MftOutputStreamInfo info);
            [PreserveSig] int GetAttributes([MarshalAs(UnmanagedType.Interface)] out IMfAttributes? attributes);
            [PreserveSig] int GetInputStreamAttributes(uint id, [MarshalAs(UnmanagedType.Interface)] out IMfAttributes? attributes);
            [PreserveSig] int GetOutputStreamAttributes(uint id, [MarshalAs(UnmanagedType.Interface)] out IMfAttributes? attributes);
            [PreserveSig] int DeleteInputStream(uint id);
            [PreserveSig] int AddInputStreams(uint streams, IntPtr ids);
            [PreserveSig] int GetInputAvailableType(uint id, uint index, [MarshalAs(UnmanagedType.Interface)] out IMfMediaType? type);
            [PreserveSig] int GetOutputAvailableType(uint id, uint index, [MarshalAs(UnmanagedType.Interface)] out IMfMediaType? type);
            [PreserveSig] int SetInputType(uint id, [MarshalAs(UnmanagedType.Interface)] IMfMediaType? type, uint flags);
            [PreserveSig] int SetOutputType(uint id, [MarshalAs(UnmanagedType.Interface)] IMfMediaType? type, uint flags);
            [PreserveSig] int GetInputCurrentType(uint id, [MarshalAs(UnmanagedType.Interface)] out IMfMediaType? type);
            [PreserveSig] int GetOutputCurrentType(uint id, [MarshalAs(UnmanagedType.Interface)] out IMfMediaType? type);
            [PreserveSig] int GetInputStatus(uint id, out uint flags);
            [PreserveSig] int GetOutputStatus(out uint flags);
            [PreserveSig] int SetOutputBounds(long lower, long upper);
            [PreserveSig] int ProcessEvent(uint id, IntPtr mfEvent);
            [PreserveSig] int ProcessMessage(uint message, IntPtr param);
            [PreserveSig] int ProcessInput(uint id, [MarshalAs(UnmanagedType.Interface)] IMfSample sample, uint flags);
            [PreserveSig] int ProcessOutput(uint flags, uint count, ref MftOutputDataBuffer sample, out uint status);
        }
    }
}
