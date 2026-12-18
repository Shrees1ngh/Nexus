using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Nexus.Core.Protocol;

namespace Nexus.Runtime.Remote;

/// <summary>
/// Bounded, whitelisted Windows input and master-volume executor.
/// Never executes arbitrary shell commands or unwhitelisted system hotkeys.
/// </summary>
[SupportedOSPlatform("windows")]
public static class WindowsPcInputExecutor
{
    public const int InputTypeMouse = 0;
    public const int InputTypeKeyboard = 1;

    private const uint MouseEventMove = 0x0001;
    private const uint MouseEventLeftDown = 0x0002;
    private const uint MouseEventLeftUp = 0x0004;
    private const uint MouseEventRightDown = 0x0008;
    private const uint MouseEventRightUp = 0x0010;
    private const uint MouseEventMiddleDown = 0x0020;
    private const uint MouseEventMiddleUp = 0x0040;
    private const uint MouseEventWheel = 0x0800;
    private const uint MouseEventHWheel = 0x1000;
    private const uint MouseEventAbsolute = 0x8000;
    private const uint MouseEventVirtualDesk = 0x4000;

    private const uint KeyEventExtendedKey = 0x0001;
    private const uint KeyEventKeyUp = 0x0002;
    private const uint KeyEventUnicode = 0x0004;

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeInput
    {
        public int Type;
        public InputData Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct InputData
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public HardwareInput Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HardwareInput
    {
        public uint Msg;
        public ushort ParamL;
        public ushort ParamH;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, [In] NativeInput[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool IsPwrSuspendAllowed();

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool IsPwrHibernateAllowed();

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SetSuspendState(
        [MarshalAs(UnmanagedType.U1)] bool hibernate,
        [MarshalAs(UnmanagedType.U1)] bool forceCritical,
        [MarshalAs(UnmanagedType.U1)] bool disableWakeEvent);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValue(string? lpSystemName, string lpName, out Luid lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr tokenHandle,
        [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
        ref TokenPrivileges newState,
        int bufferLength,
        IntPtr previousState,
        IntPtr returnLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitiateSystemShutdownEx(
        string? lpMachineName,
        string? lpMessage,
        uint dwTimeout,
        [MarshalAs(UnmanagedType.Bool)] bool bForceAppsClosed,
        [MarshalAs(UnmanagedType.Bool)] bool bRebootAfterShutdown,
        uint dwReason);

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public Luid Luid;
        public uint Attributes;
    }

    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;
    private const uint ShutdownReasonApplication = 0x00040000;
    private const uint ShutdownReasonMinorMaintenance = 0x00000001;

    public static bool MoveRelative(int dx, int dy)
    {
        var input = new NativeInput
        {
            Type = InputTypeMouse,
            Data = new InputData { Mouse = new MouseInput { Dx = dx, Dy = dy, Flags = MouseEventMove } }
        };
        return SendInput(1, [input], Marshal.SizeOf<NativeInput>()) == 1;
    }

    public static bool MoveAbsoluteWithinBounds(double normX, double normY, int boundsX, int boundsY, int boundsWidth, int boundsHeight)
    {
        var vx = GetSystemMetrics(SmXVirtualScreen);
        var vy = GetSystemMetrics(SmYVirtualScreen);
        var vw = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        var vh = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));

        var cx = boundsX + (Math.Clamp(normX, 0.0, 1.0) * Math.Max(1, boundsWidth - 1));
        var cy = boundsY + (Math.Clamp(normY, 0.0, 1.0) * Math.Max(1, boundsHeight - 1));

        var absX = (int)Math.Round(((cx - vx) / Math.Max(1, vw - 1)) * 65535.0);
        var absY = (int)Math.Round(((cy - vy) / Math.Max(1, vh - 1)) * 65535.0);

        var input = new NativeInput
        {
            Type = InputTypeMouse,
            Data = new InputData
            {
                Mouse = new MouseInput
                {
                    Dx = Math.Clamp(absX, 0, 65535),
                    Dy = Math.Clamp(absY, 0, 65535),
                    Flags = MouseEventMove | MouseEventAbsolute | MouseEventVirtualDesk
                }
            }
        };
        return SendInput(1, [input], Marshal.SizeOf<NativeInput>()) == 1;
    }

    public static bool MouseButtonAction(string action, string? button, bool doubleClick = false)
    {
        var (downFlag, upFlag) = button switch
        {
            PcRemoteButtons.Right => (MouseEventRightDown, MouseEventRightUp),
            PcRemoteButtons.Middle => (MouseEventMiddleDown, MouseEventMiddleUp),
            _ => (MouseEventLeftDown, MouseEventLeftUp)
        };

        var list = new List<NativeInput>(4);
        if (action == PcRemoteActions.PointerDown)
        {
            list.Add(MakeMouse(downFlag));
        }
        else if (action == PcRemoteActions.PointerUp)
        {
            list.Add(MakeMouse(upFlag));
        }
        else
        {
            list.Add(MakeMouse(downFlag));
            list.Add(MakeMouse(upFlag));
            if (doubleClick)
            {
                list.Add(MakeMouse(downFlag));
                list.Add(MakeMouse(upFlag));
            }
        }

        var arr = list.ToArray();
        return SendInput((uint)arr.Length, arr, Marshal.SizeOf<NativeInput>()) == (uint)arr.Length;
    }

    public static bool Scroll(int dx, int dy)
    {
        var list = new List<NativeInput>(2);
        if (dy != 0)
        {
            list.Add(new NativeInput
            {
                Type = InputTypeMouse,
                Data = new InputData { Mouse = new MouseInput { Flags = MouseEventWheel, MouseData = unchecked((uint)dy) } }
            });
        }
        if (dx != 0)
        {
            list.Add(new NativeInput
            {
                Type = InputTypeMouse,
                Data = new InputData { Mouse = new MouseInput { Flags = MouseEventHWheel, MouseData = unchecked((uint)dx) } }
            });
        }
        if (list.Count == 0) return true;
        var arr = list.ToArray();
        return SendInput((uint)arr.Length, arr, Marshal.SizeOf<NativeInput>()) == (uint)arr.Length;
    }

    public static bool TypeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var inputs = new List<NativeInput>(text.Length * 2);
        foreach (var ch in text)
        {
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                AppendVk(inputs, 0x0D, extended: false);
                continue;
            }
            if (ch == '\t')
            {
                AppendVk(inputs, 0x09, extended: false);
                continue;
            }

            inputs.Add(new NativeInput
            {
                Type = InputTypeKeyboard,
                Data = new InputData { Keyboard = new KeyboardInput { ScanCode = ch, Flags = KeyEventUnicode } }
            });
            inputs.Add(new NativeInput
            {
                Type = InputTypeKeyboard,
                Data = new InputData { Keyboard = new KeyboardInput { ScanCode = ch, Flags = KeyEventUnicode | KeyEventKeyUp } }
            });
        }

        if (inputs.Count == 0) return true;
        var arr = inputs.ToArray();
        return SendInput((uint)arr.Length, arr, Marshal.SizeOf<NativeInput>()) > 0;
    }

    public static bool TapKey(string keyName)
    {
        var (vk, extended) = ResolveVirtualKey(keyName);
        if (vk == 0) return false;
        var list = new List<NativeInput>(2);
        AppendVk(list, vk, extended);
        var arr = list.ToArray();
        return SendInput((uint)arr.Length, arr, Marshal.SizeOf<NativeInput>()) == (uint)arr.Length;
    }

    public static bool ExecutePresentation(string command)
    {
        if (command == PcRemotePresentationCommands.StartCurrent)
        {
            var list = new List<NativeInput>(4)
            {
                MakeVkInput(0x10, keyUp: false, extended: false), // VK_SHIFT down
                MakeVkInput(0x74, keyUp: false, extended: false), // VK_F5 down
                MakeVkInput(0x74, keyUp: true, extended: false),  // VK_F5 up
                MakeVkInput(0x10, keyUp: true, extended: false)   // VK_SHIFT up
            };
            var arr = list.ToArray();
            return SendInput((uint)arr.Length, arr, Marshal.SizeOf<NativeInput>()) == (uint)arr.Length;
        }

        var key = command switch
        {
            PcRemotePresentationCommands.StartBeginning => "f5",
            PcRemotePresentationCommands.Next => "right",
            PcRemotePresentationCommands.Previous => "left",
            PcRemotePresentationCommands.BlackScreen => "b",
            PcRemotePresentationCommands.Exit => "escape",
            _ => string.Empty
        };
        return !string.IsNullOrEmpty(key) && TapKey(key);
    }

    public static bool LockCurrentSession() => LockWorkStation();

    public static bool IsSleepSupported()
    {
        try { return IsPwrSuspendAllowed(); }
        catch { return false; }
    }

    public static bool IsHibernateSupported()
    {
        try { return IsPwrHibernateAllowed(); }
        catch { return false; }
    }

    public static bool SuspendPc(bool hibernate, out string? error)
    {
        error = null;
        try
        {
            if (hibernate && !IsPwrHibernateAllowed())
            {
                error = "Hibernation is disabled or unsupported on this Windows PC.";
                return false;
            }
            if (!hibernate && !IsPwrSuspendAllowed())
            {
                error = "Sleep is disabled or unsupported on this Windows PC.";
                return false;
            }
            if (!SetSuspendState(hibernate, forceCritical: false, disableWakeEvent: false))
            {
                var err = Marshal.GetLastWin32Error();
                error = $"Windows rejected {(hibernate ? "hibernate" : "sleep")} request (Win32 {err}).";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool InitiateShutdownOrRestart(bool reboot, out string? error)
    {
        error = null;
        var token = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out token))
            {
                error = $"Failed to open process token (Win32 {Marshal.GetLastWin32Error()}).";
                return false;
            }

            if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", out var luid))
            {
                error = $"Failed to lookup shutdown privilege (Win32 {Marshal.GetLastWin32Error()}).";
                return false;
            }

            var tp = new TokenPrivileges
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = SePrivilegeEnabled
            };

            if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero) ||
                Marshal.GetLastWin32Error() != 0)
            {
                error = $"Shutdown privilege was not granted (Win32 {Marshal.GetLastWin32Error()}).";
                return false;
            }

            var ok = InitiateSystemShutdownEx(
                lpMachineName: null,
                lpMessage: reboot ? "Restart initiated via Nexus from your paired phone." : "Shutdown initiated via Nexus from your paired phone.",
                dwTimeout: 3,
                bForceAppsClosed: false,
                bRebootAfterShutdown: reboot,
                dwReason: ShutdownReasonApplication | ShutdownReasonMinorMaintenance);

            if (!ok)
            {
                error = $"Windows rejected {(reboot ? "restart" : "shutdown")} request (Win32 {Marshal.GetLastWin32Error()}).";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            if (token != IntPtr.Zero) CloseHandle(token);
        }
    }

    public static (int Percent, bool IsMuted, bool Available) GetMasterVolumeState()
    {
        try
        {
            return RunWithEndpointVolume((vol) =>
            {
                Marshal.ThrowExceptionForHR(vol.GetMasterVolumeLevelScalar(out var scalar));
                Marshal.ThrowExceptionForHR(vol.GetMute(out var muted));
                return ((int)Math.Round(Math.Clamp(scalar, 0f, 1f) * 100f), muted, true);
            });
        }
        catch
        {
            return (0, false, false);
        }
    }

    public static (int Percent, bool IsMuted, bool Ok) SetMasterVolumePercent(int percent)
    {
        try
        {
            var clamped = Math.Clamp(percent, 0, 100) / 100f;
            return RunWithEndpointVolume((vol) =>
            {
                var ctx = Guid.Empty;
                Marshal.ThrowExceptionForHR(vol.SetMasterVolumeLevelScalar(clamped, ref ctx));
                Marshal.ThrowExceptionForHR(vol.GetMute(out var muted));
                return (Math.Clamp(percent, 0, 100), muted, true);
            });
        }
        catch
        {
            return (0, false, false);
        }
    }

    public static (int Percent, bool IsMuted, bool Ok) ToggleMasterMute()
    {
        try
        {
            return RunWithEndpointVolume((vol) =>
            {
                Marshal.ThrowExceptionForHR(vol.GetMute(out var currentMute));
                var nextMute = !currentMute;
                var ctx = Guid.Empty;
                Marshal.ThrowExceptionForHR(vol.SetMute(nextMute, ref ctx));
                Marshal.ThrowExceptionForHR(vol.GetMasterVolumeLevelScalar(out var scalar));
                return ((int)Math.Round(Math.Clamp(scalar, 0f, 1f) * 100f), nextMute, true);
            });
        }
        catch
        {
            return (0, false, false);
        }
    }

    private static T RunWithEndpointVolume<T>(Func<IAudioEndpointVolume, T> action)
    {
        var enumeratorType = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"))
            ?? throw new InvalidOperationException("MMDeviceEnumerator unavailable.");
        var enumerator = (IMMDeviceEnumerator)(Activator.CreateInstance(enumeratorType)
            ?? throw new InvalidOperationException("Failed to create MMDeviceEnumerator."));
        IMMDevice? device = null;
        IAudioEndpointVolume? endpointVolume = null;
        try
        {
            Marshal.ThrowExceptionForHR(enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out device));
            var iid = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");
            Marshal.ThrowExceptionForHR(device.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out var obj));
            endpointVolume = (IAudioEndpointVolume)obj;
            return action(endpointVolume);
        }
        finally
        {
            if (endpointVolume is not null) Marshal.FinalReleaseComObject(endpointVolume);
            if (device is not null) Marshal.FinalReleaseComObject(device);
            Marshal.FinalReleaseComObject(enumerator);
        }
    }

    private static NativeInput MakeMouse(uint flags) => new()
    {
        Type = InputTypeMouse,
        Data = new InputData { Mouse = new MouseInput { Flags = flags } }
    };

    private static NativeInput MakeVkInput(ushort vk, bool keyUp, bool extended)
    {
        var flags = 0u;
        if (extended) flags |= KeyEventExtendedKey;
        if (keyUp) flags |= KeyEventKeyUp;
        return new NativeInput
        {
            Type = InputTypeKeyboard,
            Data = new InputData { Keyboard = new KeyboardInput { VirtualKey = vk, Flags = flags } }
        };
    }

    private static void AppendVk(List<NativeInput> inputs, ushort vk, bool extended)
    {
        inputs.Add(MakeVkInput(vk, keyUp: false, extended));
        inputs.Add(MakeVkInput(vk, keyUp: true, extended));
    }

    private static (ushort Vk, bool Extended) ResolveVirtualKey(string keyName) => keyName switch
    {
        "enter" => (0x0D, false),
        "backspace" => (0x08, false),
        "tab" => (0x09, false),
        "escape" => (0x1B, false),
        "space" => (0x20, false),
        "up" => (0x26, true),
        "down" => (0x28, true),
        "left" => (0x25, true),
        "right" => (0x27, true),
        "home" => (0x24, true),
        "end" => (0x23, true),
        "page_up" => (0x21, true),
        "page_down" => (0x22, true),
        "f5" => (0x74, false),
        "b" => (0x42, false),
        "media_next" => (0xB0, true),
        "media_prev" => (0xB1, true),
        "media_stop" => (0xB2, true),
        "media_play_pause" => (0xB3, true),
        "volume_mute" => (0xAD, true),
        "volume_down" => (0xAE, true),
        "volume_up" => (0xAF, true),
        _ => (0, false)
    };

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

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int GetChannelCount(out uint channelCount);
        [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid eventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channelNumber, float levelDb, ref Guid eventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channelNumber, float level, ref Guid eventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint channelNumber, out float levelDb);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channelNumber, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool isMuted, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool isMuted);
    }
}
