using System.Runtime.InteropServices;

namespace Nexus.Runtime.Audio;

/// <summary>
/// Windows 10 20H2+ / Windows 11 Process Loopback Capture via <c>ActivateAudioInterfaceAsync</c>.
/// Taps all system audio excluding the current process tree in the software audio graph so audio
/// can keep streaming even when the laptop's hardware speaker endpoint is muted.
/// </summary>
internal static class ProcessLoopbackInterop
{
    private const string VirtualAudioDeviceProcessLoopback = "VAD\\Process_Loopback";
    private const int AudioClientActivationTypeProcessLoopback = 1;
    private const int ProcessLoopbackModeExcludeTargetProcessTree = 1;
    private const ushort VtBlob = 65;

    private static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");

    public static bool TryActivateExcludeSelfClient(out object? audioClient, Action<string>? log = null)
    {
        audioClient = null;
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
        {
            log?.Invoke("[Audio] Process Loopback requires Windows 10 21H2+ / Windows 11.");
            return false;
        }

        var paramsStruct = new AudioClientActivationParams
        {
            ActivationType = AudioClientActivationTypeProcessLoopback,
            ProcessLoopbackParams = new AudioClientProcessLoopbackParams
            {
                TargetProcessId = (uint)Environment.ProcessId,
                ProcessLoopbackMode = ProcessLoopbackModeExcludeTargetProcessTree
            }
        };

        var size = Marshal.SizeOf<AudioClientActivationParams>();
        var paramsPtr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(paramsStruct, paramsPtr, false);
            var prop = new PropVariantBlob
            {
                Vt = VtBlob,
                CbSize = (uint)size,
                PBlobData = paramsPtr
            };

            var handler = new ActivationHandler();
            var iid = IidIAudioClient;
            var hr = ActivateAudioInterfaceAsync(
                VirtualAudioDeviceProcessLoopback,
                ref iid,
                ref prop,
                handler,
                out var asyncOp);
            if (hr < 0)
            {
                log?.Invoke($"[Audio] ActivateAudioInterfaceAsync failed (hr=0x{hr:X8}).");
                return false;
            }

            try
            {
                if (!handler.Wait(TimeSpan.FromSeconds(3)))
                {
                    log?.Invoke("[Audio] Process Loopback activation timed out.");
                    return false;
                }

                if (handler.ActivateHr < 0 || handler.ActivatedInterface is null)
                {
                    log?.Invoke($"[Audio] Process Loopback completed with error (hr=0x{handler.ActivateHr:X8}).");
                    return false;
                }

                audioClient = handler.ActivatedInterface;
                log?.Invoke("[Audio] Process Loopback activated (software mix, excludes Nexus).");
                return true;
            }
            finally
            {
                if (asyncOp is not null) Marshal.ReleaseComObject(asyncOp);
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"[Audio] Process Loopback unavailable: {ex.Message}");
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(paramsPtr);
        }
    }

    public static IntPtr AllocatePcm48kStereo16Format()
    {
        const ushort formatPcm = 1;
        const ushort channels = 2;
        const uint sampleRate = 48_000;
        const ushort bitsPerSample = 16;
        const ushort blockAlign = channels * (bitsPerSample / 8);
        const uint avgBytesPerSec = sampleRate * blockAlign;

        var ptr = Marshal.AllocCoTaskMem(18);
        Marshal.WriteInt16(ptr, 0, unchecked((short)formatPcm));
        Marshal.WriteInt16(ptr, 2, unchecked((short)channels));
        Marshal.WriteInt32(ptr, 4, unchecked((int)sampleRate));
        Marshal.WriteInt32(ptr, 8, unchecked((int)avgBytesPerSec));
        Marshal.WriteInt16(ptr, 12, unchecked((short)blockAlign));
        Marshal.WriteInt16(ptr, 14, unchecked((short)bitsPerSample));
        Marshal.WriteInt16(ptr, 16, 0);
        return ptr;
    }

    [DllImport("mmdevapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid,
        ref PropVariantBlob activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientProcessLoopbackParams
    {
        public uint TargetProcessId;
        public int ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientActivationParams
    {
        public int ActivationType;
        public AudioClientProcessLoopbackParams ProcessLoopbackParams;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariantBlob
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public uint CbSize;
        [FieldOffset(16)] public IntPtr PBlobData;
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig]
        int GetActivateResult(
            out int activateResult,
            [MarshalAs(UnmanagedType.IUnknown)] out object? activatedInterface);
    }

    [ComVisible(true)]
    private sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler
    {
        private readonly ManualResetEventSlim _done = new(false);
        public int ActivateHr { get; private set; } = unchecked((int)0x80004005);
        public object? ActivatedInterface { get; private set; }

        public bool Wait(TimeSpan timeout) => _done.Wait(timeout);

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                ActivateHr = activateOperation.GetActivateResult(out var resultHr, out var obj) < 0
                    ? unchecked((int)0x80004005)
                    : resultHr;
                ActivatedInterface = obj;
            }
            catch
            {
                ActivateHr = unchecked((int)0x80004005);
            }
            finally
            {
                _done.Set();
            }
            return 0;
        }
    }
}
