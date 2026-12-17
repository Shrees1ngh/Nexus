using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nexus.Core.Protocol;
using Nexus.Runtime.Remote;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Nexus.Runtime.PcDisplay;

public sealed record PcDisplayMonitorDescriptor(
    string DisplayId,
    string Label,
    int BoundsX,
    int BoundsY,
    int Width,
    int Height,
    bool IsPrimary)
{
    public override string ToString() => Label;
}

public sealed record PcDisplayStatusSnapshot(
    bool IsStreaming,
    string? DeviceId,
    string? ActiveDisplayId,
    int StreamWidth,
    int StreamHeight,
    double StreamFps,
    bool ClientConnected,
    IReadOnlyList<PcDisplayMonitorDescriptor> Monitors,
    string StatusMessage);

[SupportedOSPlatform("windows")]
public sealed class PcDisplayCastService : IDisposable
{
    public const int MaxEnvelopeBytes = PcDisplayProtocolConstants.MaxEnvelopeBytes;

    private readonly Func<string, string, object, string?, bool> _sendControlMessage;
    private readonly Func<string, bool> _isDeviceAuthorized;
    private readonly Func<string, bool> _canInjectTouch;
    private readonly Func<IReadOnlyList<PcDisplayMonitorDescriptor>> _enumerateMonitors;
    private readonly Action<string>? _log;

    private readonly object _gate = new();
    private string? _activeDeviceId;
    private string? _activeSessionId;
    private string? _activeToken;
    private string? _activeDisplayId;
    private PcDisplayMonitorDescriptor? _activeMonitor;
    private ulong _streamGeneration;
    private int _maxWidth = 1280;
    private int _targetFps = 15;
    private int _quality = 72;
    private int _streamWidth;
    private int _streamHeight;
    private double _actualFps;
    private bool _isStreaming;
    private bool _clientConnected;
    private string _statusMessage = "Standby — ready to cast a PC monitor to your phone.";
    private CancellationTokenSource? _socketCts;
    private bool _disposed;

    public event Action<PcDisplayStatusSnapshot>? StatusChanged;

    public PcDisplayCastService(
        Func<string, string, object, string?, bool> sendControlMessage,
        Func<string, bool> isDeviceAuthorized,
        Func<string, bool> canInjectTouch,
        Func<IReadOnlyList<PcDisplayMonitorDescriptor>>? enumerateMonitors = null,
        Action<string>? log = null)
    {
        _sendControlMessage = sendControlMessage;
        _isDeviceAuthorized = isDeviceAuthorized;
        _canInjectTouch = canInjectTouch;
        _enumerateMonitors = enumerateMonitors ?? NativeEnumerateMonitors;
        _log = log;
    }

    public PcDisplayStatusSnapshot CurrentSnapshot
    {
        get
        {
            var monitors = _enumerateMonitors();
            lock (_gate)
            {
                return new PcDisplayStatusSnapshot(
                    _isStreaming,
                    _activeDeviceId,
                    _activeDisplayId ?? monitors.FirstOrDefault(m => m.IsPrimary)?.DisplayId ?? monitors.FirstOrDefault()?.DisplayId,
                    _streamWidth,
                    _streamHeight,
                    _actualFps,
                    _clientConnected,
                    monitors,
                    _statusMessage);
            }
        }
    }

    public void OnDeviceSessionConnected(string deviceId, IReadOnlyList<string> peerCapabilities)
    {
        if (!peerCapabilities.Contains(PcDisplayProtocolConstants.CapabilityPcDisplayV1, StringComparer.Ordinal))
        {
            return;
        }
        PushStateToDevice(deviceId);
    }

    public void OnPeerDisconnected(string deviceId)
    {
        bool match;
        lock (_gate) { match = string.Equals(_activeDeviceId, deviceId, StringComparison.Ordinal); }
        if (match) StopSession("Phone disconnected.", notifyPeer: false);
    }

    public void OnDeviceRevoked(string deviceId) => OnPeerDisconnected(deviceId);

    public (bool Started, string Message) StartSessionForDevice(
        string deviceId,
        string? requestedDisplayId = null,
        int maxWidth = 1280,
        int targetFps = 15,
        int quality = 72)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || !_isDeviceAuthorized(deviceId))
        {
            return (false, "Connect and authenticate your phone first.");
        }

        var monitors = _enumerateMonitors();
        if (monitors.Count == 0)
        {
            return (false, "No active Windows display detected.");
        }

        var monitor = (!string.IsNullOrWhiteSpace(requestedDisplayId)
            ? monitors.FirstOrDefault(m => string.Equals(m.DisplayId, requestedDisplayId, StringComparison.Ordinal))
            : null) ?? monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];

        var safeMaxW = Math.Clamp(maxWidth, 640, 1920);
        var scale = monitor.Width > safeMaxW ? safeMaxW / (double)monitor.Width : 1.0;
        var outW = Math.Max(320, ((int)Math.Round(monitor.Width * scale)) & ~1);
        var outH = Math.Max(240, ((int)Math.Round(monitor.Height * scale)) & ~1);

        var sessionId = Guid.NewGuid().ToString("N");
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        ulong gen;
        CancellationTokenSource? prevCts;

        lock (_gate)
        {
            if (_disposed) return (false, "Service disposed.");
            prevCts = _socketCts;
            _socketCts = null;
            _activeDeviceId = deviceId;
            _activeSessionId = sessionId;
            _activeToken = token;
            _activeDisplayId = monitor.DisplayId;
            _activeMonitor = monitor;
            _maxWidth = safeMaxW;
            _targetFps = Math.Clamp(targetFps, PcDisplayProtocolConstants.MinFps, PcDisplayProtocolConstants.MaxFps);
            _quality = Math.Clamp(quality, 40, 92);
            _streamWidth = outW;
            _streamHeight = outH;
            _streamGeneration++;
            gen = _streamGeneration;
            _isStreaming = true;
            _clientConnected = false;
            _actualFps = 0;
            _statusMessage = $"Waiting for phone viewer ({monitor.Label} • {outW}x{outH})...";
        }

        try { prevCts?.Cancel(); } catch { }

        var accept = new PcDisplaySessionAcceptPayload(
            sessionId,
            token,
            PcDisplayProtocolConstants.WebSocketDisplayPath,
            monitor.DisplayId,
            outW,
            outH,
            gen);

        var sent = _sendControlMessage(deviceId, MessageTypes.PcDisplaySessionAccept, accept, null);
        if (!sent)
        {
            StopSession("Could not send display session to phone.", notifyPeer: false);
            return (false, "Failed to reach phone.");
        }

        PushStateToDevice(deviceId);
        RaiseStatusChanged();
        return (true, $"Casting {monitor.Label} ({outW}x{outH}).");
    }

    public void StopSession(string reason = "Stopped on Windows.", bool notifyPeer = true)
    {
        string? devId;
        string? sid;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            devId = _activeDeviceId;
            sid = _activeSessionId;
            cts = _socketCts;
            _socketCts = null;
            _activeDeviceId = null;
            _activeSessionId = null;
            _activeToken = null;
            _activeMonitor = null;
            _isStreaming = false;
            _clientConnected = false;
            _actualFps = 0;
            _statusMessage = reason;
        }

        try { cts?.Cancel(); } catch { }
        if (notifyPeer && devId is not null && sid is not null)
        {
            _sendControlMessage(devId, MessageTypes.PcDisplaySessionStop, new PcDisplaySessionStopPayload(sid, reason), null);
            PushStateToDevice(devId);
        }
        RaiseStatusChanged();
    }

    public void HandleControlMessage(string deviceId, string sessionId, string messageType, JsonElement? payload)
    {
        switch (messageType)
        {
            case MessageTypes.PcDisplaySessionRequest:
            {
                PcDisplaySessionRequestPayload? req;
                try { req = payload?.Deserialize<PcDisplaySessionRequestPayload>(ProtocolJson.Options); }
                catch { return; }
                var (ok, msg) = StartSessionForDevice(
                    deviceId,
                    req?.DisplayId,
                    req?.MaxWidth ?? 1280,
                    req?.TargetFps ?? 15,
                    req?.Quality ?? 72);
                if (!ok)
                {
                    _sendControlMessage(deviceId, MessageTypes.PcDisplaySessionReject,
                        new PcDisplaySessionRejectPayload(req?.SessionId ?? sessionId, "unavailable", msg), null);
                }
                break;
            }

            case MessageTypes.PcDisplaySessionStop:
            {
                PcDisplaySessionStopPayload? stop;
                try { stop = payload?.Deserialize<PcDisplaySessionStopPayload>(ProtocolJson.Options); }
                catch { return; }
                bool matches;
                lock (_gate) { matches = string.Equals(_activeDeviceId, deviceId, StringComparison.Ordinal); }
                if (matches) StopSession(stop?.Reason ?? "Stopped on phone.", notifyPeer: false);
                break;
            }

            case MessageTypes.PcDisplayInput:
            {
                PcDisplayInputPayload? input;
                try { input = payload?.Deserialize<PcDisplayInputPayload>(ProtocolJson.Options); }
                catch { return; }
                if (input is null || !_canInjectTouch(deviceId)) return;

                PcDisplayMonitorDescriptor? mon;
                string? activeSid;
                lock (_gate)
                {
                    if (!string.Equals(_activeDeviceId, deviceId, StringComparison.Ordinal) || !_isStreaming) return;
                    mon = _activeMonitor;
                    activeSid = _activeSessionId;
                }
                if (mon is null || !string.Equals(activeSid, input.SessionId, StringComparison.Ordinal)) return;

                WindowsPcInputExecutor.MoveAbsoluteWithinBounds(
                    input.NormalizedX, input.NormalizedY,
                    mon.BoundsX, mon.BoundsY, mon.Width, mon.Height);

                switch (input.Action)
                {
                    case "tap":
                        WindowsPcInputExecutor.MouseButtonAction(PcRemoteActions.PointerClick, PcRemoteButtons.Left);
                        break;
                    case "right_click":
                        WindowsPcInputExecutor.MouseButtonAction(PcRemoteActions.PointerClick, PcRemoteButtons.Right);
                        break;
                    case "down":
                        WindowsPcInputExecutor.MouseButtonAction(PcRemoteActions.PointerDown, PcRemoteButtons.Left);
                        break;
                    case "up":
                        WindowsPcInputExecutor.MouseButtonAction(PcRemoteActions.PointerUp, PcRemoteButtons.Left);
                        break;
                }
                break;
            }
        }
    }

    public async Task HandleWebSocketAsync(HttpContext context, CancellationToken hostCt)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var reqSession = context.Request.Headers[PcDisplayProtocolConstants.HeaderSession].ToString();
        var reqToken = context.Request.Headers[PcDisplayProtocolConstants.HeaderToken].ToString();

        string? devId;
        string? expSession;
        string? expToken;
        PcDisplayMonitorDescriptor? monitor;
        ulong gen;
        int outW, outH, targetFps, quality;

        lock (_gate)
        {
            devId = _activeDeviceId;
            expSession = _activeSessionId;
            expToken = _activeToken;
            monitor = _activeMonitor;
            gen = _streamGeneration;
            outW = _streamWidth;
            outH = _streamHeight;
            targetFps = _targetFps;
            quality = _quality;
        }

        if (string.IsNullOrWhiteSpace(devId) ||
            string.IsNullOrWhiteSpace(expSession) ||
            string.IsNullOrWhiteSpace(expToken) ||
            monitor is null ||
            !string.Equals(reqSession, expSession, StringComparison.Ordinal) ||
            !FixedTimeTokenEquals(reqToken, expToken) ||
            !_isDeviceAuthorized(devId))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using var ws = await context.WebSockets.AcceptWebSocketAsync();
        using var socketCts = CancellationTokenSource.CreateLinkedTokenSource(hostCt);
        lock (_gate)
        {
            _socketCts?.Cancel();
            _socketCts = socketCts;
            _clientConnected = true;
            _statusMessage = $"Casting {monitor.Label} ({outW}x{outH}) to phone";
        }
        RaiseStatusChanged();

        var frameIntervalMs = Math.Max(30, 1000 / Math.Clamp(targetFps, 2, 30));
        var captureBuffer = new byte[outW * outH * 4];
        ulong seq = 0;
        ulong lastHash = 0;
        var lastSendTicks = 0L;
        var fpsWindowStart = Stopwatch.GetTimestamp();
        var fpsCount = 0;

        try
        {
            var receiveTask = DrainCloseAsync(ws, socketCts.Token);
            while (!socketCts.Token.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var swStart = Stopwatch.GetTimestamp();
                if (CaptureMonitorBgra(monitor.BoundsX, monitor.BoundsY, monitor.Width, monitor.Height, outW, outH, captureBuffer))
                {
                    var hash = ComputeSampledHash(captureBuffer);
                    var nowTicks = Stopwatch.GetTimestamp();
                    var msSinceLast = lastSendTicks == 0 ? 10_000 : ((nowTicks - lastSendTicks) * 1000.0 / Stopwatch.Frequency);
                    if (hash != lastHash || msSinceLast >= 1800)
                    {
                        lastHash = hash;
                        var jpeg = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 10240)
                            ? await EncodeBgraToJpegAsync(captureBuffer, outW, outH, quality, socketCts.Token)
                            : [];
                        if (jpeg.Length > 0 && jpeg.Length <= PcDisplayBinaryProtocol.MaxPayloadBytes && ws.State == WebSocketState.Open)
                        {
                            seq++;
                            var packet = PcDisplayBinaryProtocol.Encode(new PcDisplayBinaryProtocol.DisplayFramePacket(
                                gen, seq, (ushort)outW, (ushort)outH,
                                PcDisplayBinaryProtocol.FrameFlags.KeyFrame, jpeg));
                            await ws.SendAsync(new ArraySegment<byte>(packet), WebSocketMessageType.Binary, true, socketCts.Token);
                            lastSendTicks = Stopwatch.GetTimestamp();
                            fpsCount++;
                        }
                    }
                }

                var now = Stopwatch.GetTimestamp();
                var windowSec = (now - fpsWindowStart) / (double)Stopwatch.Frequency;
                if (windowSec >= 1.5)
                {
                    lock (_gate)
                    {
                        _actualFps = fpsCount / windowSec;
                    }
                    fpsCount = 0;
                    fpsWindowStart = now;
                    RaiseStatusChanged();
                }

                var elapsedMs = (int)((Stopwatch.GetTimestamp() - swStart) * 1000.0 / Stopwatch.Frequency);
                var delayMs = Math.Max(10, frameIntervalMs - elapsedMs);
                await Task.Delay(delayMs, socketCts.Token);
            }
            await receiveTask;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log?.Invoke($"[PcDisplay] /ws/display error: {ex.Message}");
        }
        finally
        {
            lock (_gate)
            {
                if (_socketCts == socketCts)
                {
                    _socketCts = null;
                    _clientConnected = false;
                    _isStreaming = false;
                    _actualFps = 0;
                    _statusMessage = "Standby";
                }
            }
            RaiseStatusChanged();
        }
    }

    private void PushStateToDevice(string deviceId)
    {
        var snap = CurrentSnapshot;
        var state = new PcDisplayStatePayload(
            SessionId: snap.ActiveDisplayId ?? "default",
            IsStreaming: snap.IsStreaming,
            ActiveDisplayId: snap.ActiveDisplayId,
            Width: snap.StreamWidth,
            Height: snap.StreamHeight,
            CanInjectTouch: _canInjectTouch(deviceId),
            Monitors: snap.Monitors.Select(m => new PcDisplayMonitorInfo(m.DisplayId, m.Label, m.Width, m.Height, m.IsPrimary)).ToList(),
            VirtualDriverInstalled: false);
        _sendControlMessage(deviceId, MessageTypes.PcDisplayState, state, null);
    }

    private static async Task DrainCloseAsync(WebSocket ws, CancellationToken ct)
    {
        var buf = new byte[1024];
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                if (r.MessageType == WebSocketMessageType.Close) break;
            }
        }
        catch { }
    }

    [SupportedOSPlatform("windows10.0.10240.0")]
    private static async Task<byte[]> EncodeBgraToJpegAsync(byte[] bgra, int w, int h, int quality, CancellationToken ct)
    {
        using var ras = new InMemoryRandomAccessStream();
        var props = new BitmapPropertySet
        {
            { "ImageQuality", new BitmapTypedValue(Math.Clamp(quality / 100.0, 0.35, 0.95), Windows.Foundation.PropertyType.Single) }
        };
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, ras, props).AsTask(ct);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Ignore,
            (uint)w,
            (uint)h,
            96.0,
            96.0,
            bgra);
        await encoder.FlushAsync().AsTask(ct);

        var size = (uint)ras.Size;
        if (size == 0) return [];
        ras.Seek(0);
        var reader = new DataReader(ras.GetInputStreamAt(0));
        await reader.LoadAsync(size).AsTask(ct);
        var result = new byte[size];
        reader.ReadBytes(result);
        reader.DetachStream();
        reader.Dispose();
        return result;
    }

    private static ulong ComputeSampledHash(byte[] buffer)
    {
        ulong hash = 14695981039346656037UL;
        var step = Math.Max(64, buffer.Length / 512);
        for (var i = 0; i < buffer.Length; i += step)
        {
            hash ^= buffer[i];
            hash *= 1099511628211UL;
        }
        return hash;
    }

    private static bool FixedTimeTokenEquals(string a, string b)
    {
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private void RaiseStatusChanged()
    {
        try { StatusChanged?.Invoke(CurrentSnapshot); } catch { }
    }

    // Native Win32 GDI monitor enumeration & capture (no WinForms/System.Drawing dependency needed)
    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref Rect lprcMonitor, IntPtr dwData);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfoEx lpmi);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern bool StretchBlt(
        IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
        IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        IntPtr hdc, IntPtr hbm, uint start, uint lines,
        [Out] byte[] lpvBits, ref BitmapInfoHeader lpbmi, uint usage);

    private static IReadOnlyList<PcDisplayMonitorDescriptor> NativeEnumerateMonitors()
    {
        var list = new List<PcDisplayMonitorDescriptor>();
        var idx = 0;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref Rect _, IntPtr _) =>
        {
            idx++;
            var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
            if (GetMonitorInfoW(hMon, ref info))
            {
                var w = Math.Max(1, info.Monitor.Right - info.Monitor.Left);
                var h = Math.Max(1, info.Monitor.Bottom - info.Monitor.Top);
                var primary = (info.Flags & 1u) != 0;
                var id = string.IsNullOrWhiteSpace(info.DeviceName) ? $"DISPLAY{idx}" : info.DeviceName;
                var label = primary ? $"Display {idx} (Primary {w}x{h})" : $"Display {idx} ({w}x{h})";
                list.Add(new PcDisplayMonitorDescriptor(id, label, info.Monitor.Left, info.Monitor.Top, w, h, primary));
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    private static bool CaptureMonitorBgra(int srcX, int srcY, int srcW, int srcH, int dstW, int dstH, byte[] bgraOut)
    {
        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return false;
        var memDc = IntPtr.Zero;
        var hBmp = IntPtr.Zero;
        var oldObj = IntPtr.Zero;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            hBmp = CreateCompatibleBitmap(screenDc, dstW, dstH);
            oldObj = SelectObject(memDc, hBmp);
            SetStretchBltMode(memDc, 4 /* HALFTONE */);
            if (!StretchBlt(memDc, 0, 0, dstW, dstH, screenDc, srcX, srcY, srcW, srcH, 0x00CC0020 /* SRCCOPY */))
            {
                return false;
            }
            SelectObject(memDc, oldObj);
            oldObj = IntPtr.Zero;

            var bmi = new BitmapInfoHeader
            {
                biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                biWidth = dstW,
                biHeight = -dstH, // top-down BGRA
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            };
            var copiedLines = GetDIBits(memDc, hBmp, 0, (uint)dstH, bgraOut, ref bmi, 0 /* DIB_RGB_COLORS */);
            return copiedLines == dstH;
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldObj);
            if (hBmp != IntPtr.Zero) DeleteObject(hBmp);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopSession("PC display service disposed.", notifyPeer: false);
    }
}
