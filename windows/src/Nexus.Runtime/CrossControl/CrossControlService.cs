using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Nexus.Core.Protocol;

namespace Nexus.Runtime.CrossControl;

public enum CrossControlOwnership
{
    LocalWindows,
    Handshaking,
    ControllingAndroid,
    MirrorPending,
    MirrorActive
}

public sealed record CrossControlConfig(
    bool Enabled = false,
    string? TargetDeviceId = null,
    string Edge = "right",
    double Sensitivity = 1.8,
    double ScrollSensitivity = 1.0,
    bool NaturalScrolling = true,
    bool RightClickGoesBack = false);

public sealed record CrossControlRuntimeState(
    bool Enabled = false,
    string? TargetDeviceId = null,
    string Edge = "right",
    double Sensitivity = 1.8,
    double ScrollSensitivity = 1.0,
    bool NaturalScrolling = true,
    bool RightClickGoesBack = false,
    CrossControlOwnership Ownership = CrossControlOwnership.LocalWindows,
    string StatusMessage = "Disabled",
    bool HandshakeAccepted = false,
    bool PhoneServiceAvailable = false,
    bool PhoneAuthorized = false,
    bool PhoneUnlocked = false,
    bool PhoneReady = false,
    int PhoneWidth = 0,
    int PhoneHeight = 0,
    int PhoneRotation = 0,
    double MeasuredHz = 0,
    string? MirrorId = null,
    string? MirrorNotice = null);

public sealed record MirrorInput(string Action, double X = .5, double Y = .5,
    double StartX = .5, double StartY = .5, double Scroll = 0, string? Text = null)
{
    public bool Valid => CrossControlProtocol.IsValidNormalized(X, Y) &&
        CrossControlProtocol.IsValidNormalized(StartX, StartY) &&
        CrossControlProtocol.IsValidDelta(0, Scroll) && Action switch
        {
            "text" => Text is { Length: > 0 and <= 64 } && !Text.Any(char.IsControl),
            "click" or "drag" or "long_press" or "scroll" or "right_click" or "middle_click"
                or "enter" or "backspace" or "delete" or "space" => Text is null,
            _ => false
        };

    public static (double X, double Y)? Map(double x, double y, double width, double height, int frameWidth, int frameHeight)
    {
        if (width <= 0 || height <= 0 || frameWidth <= 0 || frameHeight <= 0) return null;
        var scale = Math.Min(width / frameWidth, height / frameHeight);
        var fx = .5 + (x - width / 2) / (frameWidth * scale);
        var fy = .5 + (y - height / 2) / (frameHeight * scale);
        return CrossControlProtocol.IsValidNormalized(fx, fy) ? (fx, fy) : null;
    }
}

/// <summary>
/// Manages seamless Cross Control mouse capture, edge switching, click suppression,
/// scroll coalescing, and emergency release on Windows using WH_MOUSE_LL and WH_KEYBOARD_LL.
/// </summary>
public sealed class CrossControlService : IDisposable
{
    private const int WH_MOUSE_LL = 14;
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_QUIT = 0x0012;
    private const int WM_APP_RESTORE_CURSOR = 0x8001;
    private const int WM_APP_PARK_CURSOR = 0x8002;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_MOUSEHWHEEL = 0x020E;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const uint LLMHF_INJECTED = 0x00000001;
    private const int VK_ESCAPE = 0x1B;
    private const int VK_CONTROL = 0x11;
    private const int VK_LCONTROL = 0xA2;
    private const int VK_RCONTROL = 0xA3;
    private const int VK_SHIFT = 0x10;
    private const int VK_LSHIFT = 0xA0;
    private const int VK_RSHIFT = 0xA1;
    private const int VK_MENU = 0x12;
    private const int VK_LMENU = 0xA4;
    private const int VK_RMENU = 0xA5;
    private const int VK_CAPITAL = 0x14;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const uint OCR_NORMAL = 32512;
    private const uint OCR_IBEAM = 32513;
    private const uint OCR_HAND = 32649;
    private const uint SPI_SETCURSORS = 0x0057;

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint idThread, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int X, int Y);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    [DllImport("user32.dll")]
    private static extern int ToUnicode(uint wVirtKey, uint wScanCode, byte[] lpKeyState, [Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pwszBuff, int cchBuff, uint wFlags);

    [DllImport("user32.dll")]
    private static extern bool SetSystemCursor(IntPtr hcur, uint id);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateCursor(IntPtr hInst, int xHotSpot, int yHotSpot, int nWidth, int nHeight, byte[] pvANDPlane, byte[] pvXORPlane);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private sealed record PhoneStatusSnapshot(
        bool ServiceAvailable,
        bool Authorized,
        bool Unlocked,
        bool Ready,
        int Width,
        int Height,
        int Rotation);

    private readonly Func<string, string, string, JsonElement, bool> _sendEnvelope;
    private readonly Func<IReadOnlyList<AuthenticatedSessionInfo>> _getSessions;
    private readonly Action<string> _log;
    private readonly object _lock = new();
    private readonly Dictionary<string, PhoneStatusSnapshot> _deviceStatuses = new(StringComparer.Ordinal);

    private CrossControlConfig _config = new();
    private CrossControlOwnership _ownership = CrossControlOwnership.LocalWindows;
    private string _statusMessage = "Disabled";
    private bool _handshakeAccepted;
    private bool _phoneServiceAvailable;
    private bool _phoneAuthorized;
    private bool _phoneUnlocked;
    private bool _phoneReady;
    private int _phoneWidth;
    private int _phoneHeight;
    private int _phoneRotation;

    private string? _activeDeviceId;
    private string? _activeSessionId;
    private string? _activeNonce;
    private string? _mirrorId;
    private string? _mirrorNotice;
    private long _handshakeStartedTick;
    private long _lastReturnTick;
    private int _edgePushCount;
    private double _lastEntryYFrac = 0.5;

    private int _anchorX;
    private int _anchorY;
    private double _pendingDx;
    private double _pendingDy;
    private long _lastMoveSentTick;
    private double _pendingScrollX;
    private double _pendingScrollY;
    private long _lastScrollSentTick;

    private long _hzWindowStartTick;
    private int _hzMoveCount;
    private double _measuredHz;

    private bool _leftButtonDown;
    private bool _rightButtonDown;
    private bool _middleButtonDown;
    private long _leftDownTick;
    private long _lastClickTick;
    private double _dragDx;
    private double _dragDy;

    private Thread? _hookThread;
    private uint _hookThreadId;
    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;
    private HookProc? _mouseProc;
    private HookProc? _keyboardProc;
    private bool _disposed;

    private bool _cursorHidden;
    private bool _waitingForInitialAnchor;
    private bool _pendingRestoreCursor;
    private int _pendingRestoreX;
    private int _pendingRestoreY;

    public event Action? StateChanged;

    public CrossControlService(
        Func<string, string, string, JsonElement, bool> sendEnvelope,
        Func<IReadOnlyList<AuthenticatedSessionInfo>> getSessions,
        Action<string> log)
    {
        _sendEnvelope = sendEnvelope;
        _getSessions = getSessions;
        _log = log;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => RestoreWindowsCursor();
    }

    public CrossControlRuntimeState GetState()
    {
        lock (_lock)
        {
            return new CrossControlRuntimeState(
                _config.Enabled,
                _config.TargetDeviceId,
                _config.Edge,
                _config.Sensitivity,
                _config.ScrollSensitivity,
                _config.NaturalScrolling,
                _config.RightClickGoesBack,
                _ownership,
                _statusMessage,
                _handshakeAccepted,
                _phoneServiceAvailable,
                _phoneAuthorized,
                _phoneUnlocked,
                _phoneReady,
                _phoneWidth,
                _phoneHeight,
                _phoneRotation,
                _measuredHz, _mirrorId, _mirrorNotice);
        }
    }

    public bool StartMirrorControl(string deviceId, string mirrorId)
    {
        var session = _getSessions().Where(s => s.DeviceId == deviceId &&
            s.Capabilities?.Contains(CrossControlProtocol.Capability) == true)
            .OrderByDescending(s => s.ConnectedAtUtc).ThenBy(s => s.SessionId, StringComparer.Ordinal).FirstOrDefault();
        if (session is null || string.IsNullOrWhiteSpace(mirrorId)) return false;
        var nonce = Guid.NewGuid().ToString("N");
        lock (_lock)
        {
            if (_disposed || _ownership != CrossControlOwnership.LocalWindows) return false;
            _activeDeviceId = deviceId;
            _activeSessionId = session.SessionId;
            _activeNonce = nonce;
            _mirrorId = mirrorId;
            _mirrorNotice = null;
            _ownership = CrossControlOwnership.MirrorPending;
        }
        var request = JsonSerializer.SerializeToElement(new { nonce, mirrorId }, ProtocolJson.Options);
        if (!_sendEnvelope(deviceId, session.SessionId, CrossControlProtocol.SessionRequest, request))
        {
            StopMirrorControl(mirrorId);
            return false;
        }
        StateChanged?.Invoke();
        _ = ExpireMirrorRequestAsync(nonce);
        return true;
    }

    private async Task ExpireMirrorRequestAsync(string nonce)
    {
        await Task.Delay(5000).ConfigureAwait(false);
        string dev, sess;
        lock (_lock)
        {
            if (_ownership != CrossControlOwnership.MirrorPending || _activeNonce != nonce) return;
            dev = _activeDeviceId!;
            sess = _activeSessionId!;
            ResetOwnershipLocked(ComputeReadyStatusLocked(), false);
            _mirrorNotice = "Enable Nexus Accessibility and authorize this PC in Cross Control on your phone.";
        }
        SendStop(dev, sess, "mirror_timeout");
        StateChanged?.Invoke();
    }

    public void StopMirrorControl(string? mirrorId = null)
    {
        string dev, sess;
        lock (_lock)
        {
            if (_mirrorId == null || (mirrorId != null && mirrorId != _mirrorId)) return;
            dev = _activeDeviceId!;
            sess = _activeSessionId!;
            ResetOwnershipLocked(ComputeReadyStatusLocked(), false);
        }
        SendStop(dev, sess, "mirror_control_stopped");
        StateChanged?.Invoke();
    }

    public bool SendMirrorInput(string deviceId, string mirrorId, MirrorInput input)
    {
        if (!input.Valid) return false;
        string nonce, session;
        lock (_lock)
        {
            if (_ownership != CrossControlOwnership.MirrorActive || _mirrorId != mirrorId ||
                _activeDeviceId != deviceId || _activeNonce == null || _activeSessionId == null) return false;
            nonce = _activeNonce;
            session = _activeSessionId;
        }
        var action = input.Action;
        var key = action is "text" or "enter" or "backspace" or "delete" or "space";
        var payload = key
            ? JsonSerializer.SerializeToElement(new { nonce, mirrorId, kind = action == "text" ? "text" : "key",
                key = action, text = input.Text }, ProtocolJson.Options)
            : JsonSerializer.SerializeToElement(new { nonce, mirrorId, action, x = input.X, y = input.Y,
                startX = input.StartX, startY = input.StartY, dy = input.Scroll }, ProtocolJson.Options);
        return _sendEnvelope(deviceId, session, key ? CrossControlProtocol.Key : CrossControlProtocol.Input, payload);
    }

    public void UpdateConfig(CrossControlConfig config)
    {
        var normalized = config with
        {
            Edge = CrossControlProtocol.IsValidEdge(config.Edge) ? config.Edge : "right",
            Sensitivity = Math.Clamp(config.Sensitivity, 0.5, 4.0),
            ScrollSensitivity = Math.Clamp(config.ScrollSensitivity, 0.5, 2.5)
        };

        bool shouldHook;
        bool wasControlling;
        string? prevDevice;
        string? prevSession;

        lock (_lock)
        {
            wasControlling = _ownership == CrossControlOwnership.ControllingAndroid;
            prevDevice = _activeDeviceId;
            prevSession = _activeSessionId;
            _config = normalized;
            if (!string.IsNullOrWhiteSpace(normalized.TargetDeviceId) &&
                _deviceStatuses.TryGetValue(normalized.TargetDeviceId, out var cached))
            {
                _phoneServiceAvailable = cached.ServiceAvailable;
                _phoneAuthorized = cached.Authorized;
                _phoneUnlocked = cached.Unlocked;
                _phoneReady = cached.Ready;
                if (cached.Width > 0) _phoneWidth = cached.Width;
                if (cached.Height > 0) _phoneHeight = cached.Height;
                _phoneRotation = cached.Rotation;
            }
            shouldHook = normalized.Enabled && !string.IsNullOrWhiteSpace(normalized.TargetDeviceId);
            if (!shouldHook && _mirrorId == null)
            {
                ResetOwnershipLocked("Disabled", restoreEdgeCursor: wasControlling);
            }
            else if (_ownership == CrossControlOwnership.LocalWindows)
            {
                _statusMessage = ComputeReadyStatusLocked();
            }
        }

        if (!shouldHook && wasControlling && prevDevice is not null && prevSession is not null)
        {
            SendStop(prevDevice, prevSession, "disabled");
        }

        if (shouldHook) StartHookThread();
        else StopHookThread();

        StateChanged?.Invoke();
    }

    private string ComputeReadyStatusLocked()
    {
        if (!_config.Enabled) return "Disabled";
        if (string.IsNullOrWhiteSpace(_config.TargetDeviceId)) return "No connected phone";
        if (!_phoneServiceAvailable) return "Accessibility permission required on phone";
        if (!_phoneAuthorized) return "Enable mouse sharing on phone";
        if (!_phoneUnlocked) return "Phone locked or screen off";
        return $"Ready · move past {_config.Edge} edge";
    }

    public void OnSessionDisconnected(string deviceId)
    {
        bool changed = false;
        bool restoreCursor = false;
        lock (_lock)
        {
            if (_config.TargetDeviceId == deviceId)
            {
                _phoneReady = false;
                _phoneUnlocked = false;
                changed = true;
            }
            if (_activeDeviceId == deviceId && _ownership != CrossControlOwnership.LocalWindows)
            {
                restoreCursor = _ownership == CrossControlOwnership.ControllingAndroid;
                ResetOwnershipLocked("Disconnected", restoreEdgeCursor: restoreCursor);
                changed = true;
            }
            else if (changed && _ownership == CrossControlOwnership.LocalWindows)
            {
                _statusMessage = ComputeReadyStatusLocked();
            }
        }
        if (changed) StateChanged?.Invoke();
    }

    public void HandleIncomingMessage(string deviceId, string sessionId, string type, JsonElement payload)
    {
        switch (type)
        {
            case CrossControlProtocol.Status:
                HandleStatus(deviceId, payload);
                break;
            case CrossControlProtocol.SessionAck:
                HandleSessionAck(deviceId, sessionId, payload);
                break;
            case CrossControlProtocol.EdgeReturn:
                HandleEdgeReturn(deviceId, payload);
                break;
            case CrossControlProtocol.SessionStop:
                HandleRemoteStop(deviceId, payload);
                break;
        }
    }

    private void HandleStatus(string deviceId, JsonElement payload)
    {
        var serviceAvail = payload.TryGetProperty("serviceAvailable", out var sa) && sa.ValueKind == JsonValueKind.True;
        var authorized = payload.TryGetProperty("authorized", out var au) && au.ValueKind == JsonValueKind.True;
        var unlocked = payload.TryGetProperty("unlocked", out var ul) && ul.ValueKind == JsonValueKind.True;
        var ready = payload.TryGetProperty("ready", out var rd) && rd.ValueKind == JsonValueKind.True;
        var w = payload.TryGetProperty("screenWidth", out var sw) && sw.TryGetInt32(out var swv) ? swv : 0;
        var h = payload.TryGetProperty("screenHeight", out var sh) && sh.TryGetInt32(out var shv) ? shv : 0;
        var rot = payload.TryGetProperty("rotation", out var rt) && rt.TryGetInt32(out var rtv) ? rtv : 0;

        bool changed = false;
        lock (_lock)
        {
            _deviceStatuses[deviceId] = new PhoneStatusSnapshot(serviceAvail, authorized, unlocked, ready, w, h, rot);
            if (_config.TargetDeviceId != deviceId && _activeDeviceId != deviceId)
            {
                return;
            }
            _phoneServiceAvailable = serviceAvail;
            _phoneAuthorized = authorized;
            _phoneUnlocked = unlocked;
            _phoneReady = ready;
            if (w > 0) _phoneWidth = w;
            if (h > 0) _phoneHeight = h;
            _phoneRotation = rot;

            if (!ready && _ownership != CrossControlOwnership.LocalWindows)
            {
                var wasControlling = _ownership == CrossControlOwnership.ControllingAndroid;
                ResetOwnershipLocked(ComputeReadyStatusLocked(), restoreEdgeCursor: wasControlling);
            }
            else if (_ownership == CrossControlOwnership.LocalWindows)
            {
                _statusMessage = ComputeReadyStatusLocked();
            }
            changed = true;
        }
        if (changed) StateChanged?.Invoke();
    }

    private void HandleSessionAck(string deviceId, string sessionId, JsonElement payload)
    {
        var nonce = payload.TryGetProperty("nonce", out var n) ? n.GetString() : null;
        var accepted = payload.TryGetProperty("accepted", out var a) && a.ValueKind == JsonValueKind.True;
        var reason = payload.TryGetProperty("reason", out var r) ? r.GetString() : null;

        bool changed = false;
        int parkX = 0;
        int parkY = 0;
        bool shouldPark = false;
        bool stopUnsupported = false;

        lock (_lock)
        {
            if (_ownership is not (CrossControlOwnership.Handshaking or CrossControlOwnership.MirrorPending) ||
                _activeDeviceId != deviceId ||
                _activeSessionId != sessionId ||
                _activeNonce != nonce)
            {
                return;
            }

            if (_ownership == CrossControlOwnership.MirrorPending)
            {
                if (accepted && payload.TryGetProperty("mirrorId", out var id) && id.GetString() == _mirrorId)
                {
                    _ownership = CrossControlOwnership.MirrorActive;
                    _handshakeAccepted = true;
                    _statusMessage = "Controlling mirrored screen";
                }
                else
                {
                    stopUnsupported = accepted;
                    ResetOwnershipLocked(ComputeReadyStatusLocked(), false);
                    _mirrorNotice = reason switch
                    {
                        "phone_locked_or_screen_off" => "Unlock your phone to control it.",
                        "not_authorized_on_phone" => "Authorize this PC in Cross Control on your phone, then restart the mirror.",
                        "mirror_not_allowed" => "Restart mirroring and choose Allow control on the phone.",
                        _ => "Check Cross Control on the phone and update both apps."
                    };
                }
            }
            else if (accepted)
            {
                int vLeft = GetSystemMetrics(SM_XVIRTUALSCREEN);
                int vTop = GetSystemMetrics(SM_YVIRTUALSCREEN);
                int vWidth = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
                int vHeight = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));
                parkX = vLeft + vWidth / 2;
                parkY = vTop + vHeight / 2;
                _anchorX = parkX;
                _anchorY = parkY;
                _waitingForInitialAnchor = true;
                _ownership = CrossControlOwnership.ControllingAndroid;
                _handshakeAccepted = true;
                _phoneReady = true;
                _hzWindowStartTick = Environment.TickCount64;
                _hzMoveCount = 0;
                _statusMessage = "Controlling phone · Ctrl+Alt+Esc to return";
                shouldPark = true;
                _log($"[CrossControl] Handshake accepted by {deviceId}");
            }
            else
            {
                if (reason == "phone_locked_or_screen_off") { _phoneUnlocked = false; _phoneReady = false; }
                if (reason == "not_authorized_on_phone") { _phoneAuthorized = false; _phoneReady = false; }
                ResetOwnershipLocked(ComputeReadyStatusLocked(), restoreEdgeCursor: false);
                _lastReturnTick = Environment.TickCount64 + 600;
                _log($"[CrossControl] Handshake rejected by {deviceId}: {reason}");
            }
            changed = true;
        }

        if (stopUnsupported) SendStop(deviceId, sessionId, "update_required");
        if (shouldPark)
        {
            if (_hookThreadId != 0)
            {
                PostThreadMessage(_hookThreadId, WM_APP_PARK_CURSOR, IntPtr.Zero, IntPtr.Zero);
            }
            else
            {
                HideWindowsCursor();
                SetCursorPos(parkX, parkY);
            }
        }
        if (changed) StateChanged?.Invoke();
    }

    private void HandleEdgeReturn(string deviceId, JsonElement payload)
    {
        var nonce = payload.TryGetProperty("nonce", out var n) ? n.GetString() : null;
        var yFrac = payload.TryGetProperty("yFraction", out var y) && y.TryGetDouble(out var yv)
            ? Math.Clamp(yv, 0.02, 0.98)
            : 0.5;

        lock (_lock)
        {
            if (_ownership != CrossControlOwnership.ControllingAndroid ||
                _activeDeviceId != deviceId ||
                _activeNonce != nonce)
            {
                return;
            }
            _lastEntryYFrac = yFrac;
            ResetOwnershipLocked(ComputeReadyStatusLocked(), restoreEdgeCursor: true);
            _lastReturnTick = Environment.TickCount64;
        }

        _log($"[CrossControl] Control returned from {deviceId} at y={yFrac:F2}");
        StateChanged?.Invoke();
    }

    private void HandleRemoteStop(string deviceId, JsonElement payload)
    {
        var reason = payload.TryGetProperty("reason", out var r) ? r.GetString() : "stopped_on_phone";
        bool changed = false;
        lock (_lock)
        {
            if (_activeDeviceId == deviceId && _ownership != CrossControlOwnership.LocalWindows)
            {
                var wasControlling = _ownership == CrossControlOwnership.ControllingAndroid;
                if (reason == "device_locked_or_screen_off") { _phoneUnlocked = false; _phoneReady = false; }
                if (reason == "authorization_revoked") { _phoneAuthorized = false; _phoneReady = false; }
                ResetOwnershipLocked(ComputeReadyStatusLocked(), restoreEdgeCursor: wasControlling);
                _lastReturnTick = Environment.TickCount64 + 600;
                changed = true;
            }
        }
        if (changed) StateChanged?.Invoke();
    }

    public void EmergencyStop(string reason = "emergency_stop")
    {
        string? dev;
        string? sess;
        lock (_lock)
        {
            if (_ownership == CrossControlOwnership.LocalWindows) return;
            var wasControlling = _ownership == CrossControlOwnership.ControllingAndroid;
            dev = _activeDeviceId;
            sess = _activeSessionId;
            ResetOwnershipLocked($"Stopped ({reason})", restoreEdgeCursor: wasControlling);
            _lastReturnTick = Environment.TickCount64 + 600;
        }
        if (dev is not null && sess is not null)
        {
            SendStop(dev, sess, reason);
        }
        _log($"[CrossControl] Emergency stop ({reason})");
        StateChanged?.Invoke();
    }

    private void ResetOwnershipLocked(string status, bool restoreEdgeCursor)
    {
        var edge = _config.Edge;
        var yFrac = _lastEntryYFrac;
        _ownership = CrossControlOwnership.LocalWindows;
        _handshakeAccepted = false;
        _activeDeviceId = null;
        _activeSessionId = null;
        _activeNonce = null;
        _mirrorId = null;
        _mirrorNotice = null;
        _pendingDx = 0;
        _pendingDy = 0;
        _pendingScrollX = 0;
        _pendingScrollY = 0;
        _edgePushCount = 0;
        _leftButtonDown = false;
        _rightButtonDown = false;
        _middleButtonDown = false;
        _dragDx = 0;
        _dragDy = 0;
        _statusMessage = status;

        if (restoreEdgeCursor)
        {
            int vLeft = GetSystemMetrics(SM_XVIRTUALSCREEN);
            int vTop = GetSystemMetrics(SM_YVIRTUALSCREEN);
            int vWidth = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
            int vHeight = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));
            int targetX = edge == "left" ? vLeft + 10 : vLeft + vWidth - 11;
            int targetY = vTop + (int)Math.Round(yFrac * (vHeight - 1));
            _pendingRestoreX = targetX;
            _pendingRestoreY = targetY;
            _pendingRestoreCursor = true;
            if (_hookThreadId != 0)
            {
                PostThreadMessage(_hookThreadId, WM_APP_RESTORE_CURSOR, IntPtr.Zero, IntPtr.Zero);
            }
            else
            {
                RestoreWindowsCursor();
                SetCursorPos(targetX, targetY);
                _pendingRestoreCursor = false;
            }
        }
        else
        {
            _pendingRestoreCursor = false;
            if (_hookThreadId != 0)
            {
                PostThreadMessage(_hookThreadId, WM_APP_RESTORE_CURSOR, IntPtr.Zero, IntPtr.Zero);
            }
            else
            {
                RestoreWindowsCursor();
            }
        }
    }

    private void HideWindowsCursor()
    {
        if (_cursorHidden) return;
        _cursorHidden = true;
        var andPlane = new byte[128];
        Array.Fill(andPlane, (byte)0xFF);
        var xorPlane = new byte[128];
        foreach (var id in new[] { OCR_NORMAL, OCR_IBEAM, OCR_HAND })
        {
            var hCur = CreateCursor(IntPtr.Zero, 0, 0, 32, 32, andPlane, xorPlane);
            if (hCur != IntPtr.Zero) SetSystemCursor(hCur, id);
        }
    }

    private void RestoreWindowsCursor()
    {
        if (!_cursorHidden) return;
        _cursorHidden = false;
        SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, 0);
    }

    private void StartHookThread()
    {
        lock (_lock)
        {
            if (_disposed || _hookThread is not null) return;
            _hookThread = new Thread(HookLoop)
            {
                IsBackground = true,
                Name = "NexusCrossControlHook"
            };
            _hookThread.SetApartmentState(ApartmentState.STA);
            _hookThread.Start();
        }
    }

    private void StopHookThread()
    {
        uint tid;
        Thread? thread;
        lock (_lock)
        {
            tid = _hookThreadId;
            thread = _hookThread;
            _hookThread = null;
            _hookThreadId = 0;
        }
        if (tid != 0) PostThreadMessage(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        thread?.Join(500);
    }

    private void HookLoop()
    {
        _hookThreadId = GetCurrentThreadId();
        _mouseProc = MouseHookCallback;
        _keyboardProc = KeyboardHookCallback;
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        var hMod = GetModuleHandle(curModule?.ModuleName);

        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, hMod, 0);
        _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, hMod, 0);

        try
        {
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == WM_APP_PARK_CURSOR)
                {
                    int px, py;
                    bool shouldHide;
                    lock (_lock)
                    {
                        shouldHide = _ownership == CrossControlOwnership.ControllingAndroid;
                        px = _anchorX;
                        py = _anchorY;
                    }
                    if (shouldHide)
                    {
                        HideWindowsCursor();
                        SetCursorPos(px, py);
                    }
                    continue;
                }
                if (msg.message == WM_APP_RESTORE_CURSOR)
                {
                    bool doMove;
                    int rx, ry;
                    lock (_lock)
                    {
                        doMove = _pendingRestoreCursor;
                        rx = _pendingRestoreX;
                        ry = _pendingRestoreY;
                        _pendingRestoreCursor = false;
                    }
                    // Move cursor to the edge FIRST while still hidden, then restore visibility
                    if (doMove) SetCursorPos(rx, ry);
                    RestoreWindowsCursor();
                    continue;
                }
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        finally
        {
            RestoreWindowsCursor();
            if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
            if (_keyboardHook != IntPtr.Zero) { UnhookWindowsHookEx(_keyboardHook); _keyboardHook = IntPtr.Zero; }
        }
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            var msg = (int)wParam;
            var isKeyDown = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
            var isKeyUp = msg == WM_KEYUP || msg == WM_SYSKEYUP;

            var ctrl = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
            var alt = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
            var shift = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;

            if (isKeyDown && kb.vkCode == VK_ESCAPE && ctrl && alt)
            {
                if (GetState().Ownership != CrossControlOwnership.LocalWindows)
                {
                    Task.Run(() => EmergencyStop("ctrl_alt_esc"));
                    return (IntPtr)1;
                }
            }

            CrossControlOwnership ownership;
            string? dev;
            string? sess;
            lock (_lock)
            {
                ownership = _ownership;
                dev = _activeDeviceId;
                sess = _activeSessionId;
            }

            if (ownership == CrossControlOwnership.ControllingAndroid && dev is not null && sess is not null)
            {
                // Let modifier keys update OS keyboard state so ToUnicode and Ctrl+Alt+Esc work cleanly
                if (kb.vkCode is VK_CONTROL or VK_LCONTROL or VK_RCONTROL or
                    VK_SHIFT or VK_LSHIFT or VK_RSHIFT or
                    VK_MENU or VK_LMENU or VK_RMENU or VK_LWIN or VK_RWIN)
                {
                    return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
                }

                if (isKeyDown)
                {
                    ForwardKeyToAndroid(dev, sess, kb.vkCode, kb.scanCode, ctrl, shift, alt);
                }
                if (isKeyDown || isKeyUp)
                {
                    return (IntPtr)1;
                }
            }
        }
        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private void ForwardKeyToAndroid(string deviceId, string sessionId, uint vkCode, uint scanCode, bool ctrl, bool shift, bool alt)
    {
        if (alt && vkCode == 0x09) // Alt+Tab -> Recents
        {
            SendInputAsync(deviceId, sessionId, _activeNonce ?? "", "recents", 0, 0);
            return;
        }
        if (ctrl && vkCode == 0x48) // Ctrl+H -> Home
        {
            SendInputAsync(deviceId, sessionId, _activeNonce ?? "", "home", 0, 0);
            return;
        }
        if (ctrl && vkCode == 0x52) // Ctrl+R -> Recents
        {
            SendInputAsync(deviceId, sessionId, _activeNonce ?? "", "recents", 0, 0);
            return;
        }
        if (ctrl && vkCode == 0x4E) // Ctrl+N -> Notifications
        {
            SendInputAsync(deviceId, sessionId, _activeNonce ?? "", "notifications", 0, 0);
            return;
        }

        var mappedKey = vkCode switch
        {
            0x0D => "enter",
            0x08 => "backspace",
            0x2E => "delete",
            0x09 => "tab",
            0x1B => "escape",
            0x20 => "space",
            0x26 => "up",
            0x28 => "down",
            0x25 => "left",
            0x27 => "right",
            0x24 => "home",
            0x23 => "end",
            0x21 => "page_up",
            0x22 => "page_down",
            0x41 when ctrl => "a",
            0x43 when ctrl => "c",
            0x56 when ctrl => "v",
            0x58 when ctrl => "x",
            0x5A when ctrl => "z",
            _ => null
        };

        if (mappedKey is not null)
        {
            var payload = JsonSerializer.SerializeToElement(
                new { kind = "key", key = mappedKey, ctrl, shift, alt },
                ProtocolJson.Options);
            _sendEnvelope(deviceId, sessionId, CrossControlProtocol.Key, payload);
            return;
        }

        if (ctrl || alt) return;

        // Populate keyState explicitly from global async/toggle state (GetKeyboardState is thread-local)
        var keyState = new byte[256];
        if (shift)
        {
            keyState[VK_SHIFT] = 0x80;
            keyState[VK_LSHIFT] = 0x80;
        }
        if ((GetKeyState(VK_CAPITAL) & 0x01) != 0)
        {
            keyState[VK_CAPITAL] = 0x01;
        }
        var sb = new System.Text.StringBuilder(8);
        var count = ToUnicode(vkCode, scanCode, keyState, sb, sb.Capacity, 0);
        if (count > 0)
        {
            var text = sb.ToString(0, count);
            if (!string.IsNullOrEmpty(text) && !char.IsControl(text[0]))
            {
                var payload = JsonSerializer.SerializeToElement(
                    new { kind = "text", text },
                    ProtocolJson.Options);
                _sendEnvelope(deviceId, sessionId, CrossControlProtocol.Key, payload);
            }
        }
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0) return CallNextHookEx(_mouseHook, nCode, wParam, lParam);

        var ms = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
        var msg = (int)wParam;
        // Ignore synthetic SetCursorPos WM_MOUSEMOVE events, but NEVER drop Precision Touchpad scroll events
        if (msg == WM_MOUSEMOVE && (ms.flags & LLMHF_INJECTED) != 0)
        {
            return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }
        var now = Environment.TickCount64;

        CrossControlOwnership ownership;
        string edge;
        double sensitivity;
        double scrollSensitivity;
        bool naturalScroll;
        bool phoneReady;
        string? targetDevice;
        string? activeDev;
        string? activeSess;
        string? activeNonce;
        int anchorX;
        int anchorY;

        lock (_lock)
        {
            if (!_config.Enabled || _mirrorId != null) return CallNextHookEx(_mouseHook, nCode, wParam, lParam);

            if (_ownership == CrossControlOwnership.Handshaking && now - _handshakeStartedTick > 1500)
            {
                ResetOwnershipLocked("Phone did not respond", restoreEdgeCursor: false);
                _lastReturnTick = now + 500;
            }

            ownership = _ownership;
            edge = _config.Edge;
            sensitivity = _config.Sensitivity;
            scrollSensitivity = _config.ScrollSensitivity;
            naturalScroll = _config.NaturalScrolling;
            phoneReady = _phoneReady;
            targetDevice = _config.TargetDeviceId;
            activeDev = _activeDeviceId;
            activeSess = _activeSessionId;
            activeNonce = _activeNonce;
            anchorX = _anchorX;
            anchorY = _anchorY;
        }

        if (ownership == CrossControlOwnership.LocalWindows)
        {
            // CRITICAL: When phone is locked/unavailable/disconnected, never capture or jump cursor!
            if (!phoneReady || targetDevice is null)
            {
                return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
            }

            if (msg == WM_MOUSEMOVE && now - _lastReturnTick > 350)
            {
                if ((GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0)
                {
                    return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
                }

                int vLeft = GetSystemMetrics(SM_XVIRTUALSCREEN);
                int vTop = GetSystemMetrics(SM_YVIRTUALSCREEN);
                int vWidth = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
                int vHeight = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));

                bool atEdge = (edge == "left" && ms.pt.x <= vLeft) ||
                              (edge == "right" && ms.pt.x >= vLeft + vWidth - 1);

                if (!atEdge)
                {
                    lock (_lock) { _edgePushCount = 0; }
                    return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
                }

                int pushes;
                lock (_lock) { pushes = ++_edgePushCount; }
                if (pushes < 2) return CallNextHookEx(_mouseHook, nCode, wParam, lParam);

                var session = _getSessions()
                    .Where(s => s.DeviceId == targetDevice && s.Capabilities?.Contains(CrossControlProtocol.Capability) == true)
                    .OrderByDescending(s => s.ConnectedAtUtc).ThenBy(s => s.SessionId, StringComparer.Ordinal)
                    .FirstOrDefault();

                if (session is not null)
                {
                    var nonce = Guid.NewGuid().ToString("N");
                    var entryY = Math.Clamp((ms.pt.y - vTop) / (double)Math.Max(1, vHeight - 1), 0.02, 0.98);

                    lock (_lock)
                    {
                        if (_ownership != CrossControlOwnership.LocalWindows)
                            return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
                        _ownership = CrossControlOwnership.Handshaking;
                        _activeDeviceId = session.DeviceId;
                        _activeSessionId = session.SessionId;
                        _activeNonce = nonce;
                        _handshakeStartedTick = now;
                        _lastEntryYFrac = entryY;
                        _edgePushCount = 0;
                        _statusMessage = "Connecting to phone…";
                    }

                    // Do NOT park cursor yet — wait for accepted=true in HandleSessionAck!
                    var reqPayload = JsonSerializer.SerializeToElement(new { nonce, edge, sensitivity, entryY }, ProtocolJson.Options);
                    _sendEnvelope(session.DeviceId, session.SessionId, CrossControlProtocol.SessionRequest, reqPayload);
                    Task.Run(() => StateChanged?.Invoke());
                }
            }
            return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        if (ownership == CrossControlOwnership.Handshaking)
        {
            return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        if (activeDev is null || activeSess is null || activeNonce is null)
        {
            return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        switch (msg)
        {
            case WM_MOUSEMOVE:
            {
                int dx, dy;
                double sendDx = 0;
                double sendDy = 0;
                bool shouldSend = false;
                bool stillControlling;

                lock (_lock)
                {
                    stillControlling = _ownership == CrossControlOwnership.ControllingAndroid;
                    if (!stillControlling) return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
                    dx = ms.pt.x - _anchorX;
                    dy = ms.pt.y - _anchorY;
                    if (_waitingForInitialAnchor)
                    {
                        // Wait until SetCursorPos(anchor) has taken effect; discard stale edge coordinates
                        if (Math.Abs(dx) > 150 || Math.Abs(dy) > 150) return (IntPtr)1;
                        _waitingForInitialAnchor = false;
                        return (IntPtr)1;
                    }
                    if (dx == 0 && dy == 0) return (IntPtr)1;
                    if (Math.Abs(dx) > 250 || Math.Abs(dy) > 250) return (IntPtr)1;

                    var speed = Math.Sqrt(dx * dx + dy * dy);
                    var accel = 1.0 + Math.Min(1.25, speed / 26.0);
                    var sdx = dx * _config.Sensitivity * accel;
                    var sdy = dy * _config.Sensitivity * accel;
                    _pendingDx += sdx;
                    _pendingDy += sdy;
                    if (_leftButtonDown)
                    {
                        _dragDx += sdx;
                        _dragDy += sdy;
                    }
                    if (now - _lastMoveSentTick >= 6)
                    {
                        sendDx = Math.Clamp(_pendingDx, -4096, 4096);
                        sendDy = Math.Clamp(_pendingDy, -4096, 4096);
                        _pendingDx = 0;
                        _pendingDy = 0;
                        _lastMoveSentTick = now;
                        shouldSend = Math.Abs(sendDx) > 0.01 || Math.Abs(sendDy) > 0.01;
                        if (shouldSend)
                        {
                            _hzMoveCount++;
                            if (now - _hzWindowStartTick >= 1000)
                            {
                                _measuredHz = _hzMoveCount * 1000.0 / Math.Max(1, now - _hzWindowStartTick);
                                _hzMoveCount = 0;
                                _hzWindowStartTick = now;
                            }
                        }
                    }
                }

                SetCursorPos(anchorX, anchorY);

                if (shouldSend)
                {
                    SendInputAsync(activeDev, activeSess, activeNonce, "move", sendDx, sendDy);
                }
                return (IntPtr)1;
            }

            case WM_LBUTTONDOWN:
                lock (_lock)
                {
                    _leftButtonDown = true;
                    _leftDownTick = now;
                    _dragDx = 0;
                    _dragDy = 0;
                }
                return (IntPtr)1;

            case WM_LBUTTONUP:
            {
                bool wasDown;
                long downDur;
                double dragDx;
                double dragDy;
                bool isDouble;

                lock (_lock)
                {
                    wasDown = _leftButtonDown;
                    _leftButtonDown = false;
                    downDur = now - _leftDownTick;
                    dragDx = _dragDx;
                    dragDy = _dragDy;
                    isDouble = now - _lastClickTick <= 320;
                    if (wasDown && Math.Abs(dragDx) <= 12 && Math.Abs(dragDy) <= 12 && downDur < 450)
                    {
                        _lastClickTick = isDouble ? 0 : now;
                    }
                }

                if (wasDown)
                {
                    if (Math.Abs(dragDx) > 12 || Math.Abs(dragDy) > 12)
                    {
                        SendInputAsync(activeDev, activeSess, activeNonce, "drag", Math.Clamp(dragDx, -4096, 4096), Math.Clamp(dragDy, -4096, 4096));
                    }
                    else if (downDur >= 450)
                    {
                        SendInputAsync(activeDev, activeSess, activeNonce, "long_press", 0, 0);
                    }
                    else if (isDouble)
                    {
                        SendInputAsync(activeDev, activeSess, activeNonce, "double_click", 0, 0);
                    }
                    else
                    {
                        SendInputAsync(activeDev, activeSess, activeNonce, "click", 0, 0);
                    }
                }
                return (IntPtr)1;
            }

            case WM_RBUTTONDOWN:
                lock (_lock) { _rightButtonDown = true; }
                return (IntPtr)1;

            case WM_RBUTTONUP:
            {
                bool wasDown;
                bool goesBack;
                lock (_lock)
                {
                    wasDown = _rightButtonDown;
                    _rightButtonDown = false;
                    goesBack = _config.RightClickGoesBack;
                }
                if (wasDown) SendInputAsync(activeDev, activeSess, activeNonce, goesBack ? "right_click" : "long_press", 0, 0);
                return (IntPtr)1;
            }

            case WM_MBUTTONDOWN:
                lock (_lock) { _middleButtonDown = true; }
                return (IntPtr)1;

            case WM_MBUTTONUP:
            {
                bool wasDown;
                lock (_lock) { wasDown = _middleButtonDown; _middleButtonDown = false; }
                if (wasDown) SendInputAsync(activeDev, activeSess, activeNonce, "middle_click", 0, 0);
                return (IntPtr)1;
            }

            case WM_MOUSEWHEEL:
            case WM_MOUSEHWHEEL:
            {
                var wheelDelta = (short)((ms.mouseData >> 16) & 0xFFFF);
                var sign = naturalScroll ? 1.0 : -1.0;
                var deltaPx = (wheelDelta / 120.0) * 520.0 * scrollSensitivity * sign;
                double sx = 0, sy = 0;
                bool sendScroll = false;

                lock (_lock)
                {
                    if (msg == WM_MOUSEHWHEEL) _pendingScrollX += deltaPx;
                    else _pendingScrollY += deltaPx;

                    if (now - _lastScrollSentTick >= 45 || Math.Abs(_pendingScrollY) >= 80 || Math.Abs(_pendingScrollX) >= 80)
                    {
                        sx = Math.Clamp(_pendingScrollX, -1400, 1400);
                        sy = Math.Clamp(_pendingScrollY, -1400, 1400);
                        if (Math.Abs(sy) > 0.5 && Math.Abs(sy) < 115) sy = Math.CopySign(115, sy);
                        if (Math.Abs(sx) > 0.5 && Math.Abs(sx) < 115) sx = Math.CopySign(115, sx);
                        _pendingScrollX = 0;
                        _pendingScrollY = 0;
                        _lastScrollSentTick = now;
                        sendScroll = Math.Abs(sx) > 0.5 || Math.Abs(sy) > 0.5;
                    }
                }
                if (sendScroll)
                {
                    SendInputAsync(activeDev, activeSess, activeNonce, "scroll", sx, sy);
                }
                return (IntPtr)1;
            }
        }

        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private void SendInputAsync(string deviceId, string sessionId, string nonce, string action, double dx, double dy)
    {
        var payload = JsonSerializer.SerializeToElement(new { nonce, action, dx, dy }, ProtocolJson.Options);
        _sendEnvelope(deviceId, sessionId, CrossControlProtocol.Input, payload);
    }

    private void SendStop(string deviceId, string sessionId, string reason)
    {
        var payload = JsonSerializer.SerializeToElement(new { reason }, ProtocolJson.Options);
        _sendEnvelope(deviceId, sessionId, CrossControlProtocol.SessionStop, payload);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        EmergencyStop("host_disposed");
        StopHookThread();
    }
}
