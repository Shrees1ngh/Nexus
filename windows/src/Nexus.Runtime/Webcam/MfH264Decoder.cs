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
/// Managed wrapper around the isolated native Media Foundation H.264 decoder helper
/// (Nexus.H264Decoder.dll, backed by CLSID_CMSH264DecoderMFT).
/// Runs strictly off the WPF UI thread and outside the virtual camera sample scheduler.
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
    private bool _disposed;

    public bool IsAvailable
    {
        get
        {
            lock (_gate)
            {
                return _handle != IntPtr.Zero && !_disposed;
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
            return NativeLibrary.TryLoad("Nexus.H264Decoder.dll", out _);
        }
    }

    public MfH264Decoder()
    {
        TryEnsureNativeLibraryLoaded();
        _handle = nexus_h264_decoder_create();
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
            if (_disposed || _handle == IntPtr.Zero) return -1;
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
            if (_disposed || _handle == IntPtr.Zero) return;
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
        }
    }
}
