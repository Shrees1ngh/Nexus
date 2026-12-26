using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using Nexus.Core.Protocol;

namespace Nexus.Runtime.Webcam;

public enum WebcamSessionState
{
    Standby,
    WaitingForStream,
    Streaming,
    Reconnecting,
    Error
}

public sealed record WebcamStatusSnapshot(
    WebcamSessionState State,
    string? DeviceId,
    string? DeviceName,
    string? SessionId,
    int Width,
    int Height,
    int RotationDegrees,
    double ReceivedFps,
    double DecodedFps,
    double BitrateKbps,
    long PacketsReceived,
    long FramesDecoded,
    long FramesDropped,
    long InvalidPackets,
    double LastFrameAgeMs,
    string? LastError);

/// <summary>
/// End-to-end Windows runtime coordinator for Wireless webcam.
/// Owns session authorization, the authenticated binary /ws/webcam WebSocket receiver,
/// bounded decode queue, Media Foundation H.264 decoder, and hardened NV12 IPC publisher.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WebcamStreamingService : IDisposable
{
    public const string SessionHeaderName = "X-Nexus-Webcam-Session";
    public const string TokenHeaderName = "X-Nexus-Webcam-Token";
    public const int MaxBinaryMessageBytes = WebcamBinaryProtocol.HeaderSizeBytes + WebcamBinaryProtocol.MaxPayloadBytes;
    public const int DecodeQueueCapacity = 10;

    private readonly Func<string, string, object, string?, bool> _sendControlMessage;
    private readonly Func<string, bool> _isDeviceAuthorized;
    private readonly Action<string>? _log;
    private readonly WebcamSessionRegistry _registry = new();
    private readonly WebcamFramePublisher _publisher;
    private readonly WebcamStreamMetrics _metrics = new();

    private readonly object _sessionGate = new();
    private int _activeProducer;
    private CancellationTokenSource? _activeSocketCts;
    private LowLatencyFrameQueue? _decodeQueue;
    private Task? _decodeTask;
    private System.Threading.Timer? _disconnectGraceTimer;
    private System.Threading.Timer? _startRequestTimer;
    private string? _startRequestId;
    private string? _startRequestDeviceId;
    private string? _graceDeviceId;
    private string? _graceSessionId;

    private long _framesDecoded;
    private long _framesDropped;
    private long _lastDecodedTimestampTicks;
    private long _windowStartTicks;
    private long _windowReceived;
    private long _windowDecoded;
    private long _windowBytes;
    private double _receivedFps;
    private double _decodedFps;
    private double _bitrateKbps;
    private string? _lastError;
    private WebcamSessionState _state = WebcamSessionState.Standby;
    private bool _disposed;

    private volatile bool _previewEnabled;
    private volatile bool _autoOrientation = true;
    private volatile bool _fillFrameMode = true; // Default Fill: upright landscape output even when phone is vertical
    private int _manualRotationOffset;
    private volatile bool _outputMirrorEnabled;
    private long _lastPreviewTick;
    private byte[]? _previewBgraBuffer;
    private byte[]? _fillBuffer;
    private readonly object _previewLock = new();
    private WebcamRemoteState _remoteState = new();

    // Bounded volatile last-authorized-frame cache for explicit freeze-frame Pause ONLY.
    // Never persisted to disk; immediately cleared on Stop, Revoke, Disconnect, or Dispose.
    private readonly object _pauseLock = new();
    private byte[]? _pausedFrameBuffer;
    private int _pausedFrameW;
    private int _pausedFrameH;
    private int _pausedFrameStride;
    private int _pausedFrameBytes;
    private ulong _pausedFrameGeneration;
    private System.Threading.Timer? _pauseKeepAliveTimer;
    private bool _sessionStartedNotified;

    public event Action<string>? PhoneSessionStarted; // Fired once per session when live frames begin (for native Windows toast)

    public WebcamStreamingService(
        Func<string, string, object, string?, bool> sendControlMessage,
        Func<string, bool> isDeviceAuthorized,
        Action<string>? log = null,
        WebcamFramePublisher? publisher = null)
    {
        _sendControlMessage = sendControlMessage;
        _isDeviceAuthorized = isDeviceAuthorized;
        _log = log;
        _publisher = publisher ?? new WebcamFramePublisher();
    }

    public event Action<WebcamStatusSnapshot>? StatusChanged;
    public event Action<byte[], int, int, ulong>? PreviewFrameReady;
    public event Action? PreviewCleared;
    public event Action<WebcamRemoteState>? RemoteStateChanged;
    public event Action<WebcamCommandAck>? CommandAckReceived;

    public WebcamSessionRegistry Registry => _registry;
    public WebcamStreamMetrics Metrics => _metrics;
    public WebcamRemoteState CurrentRemoteState => _remoteState;
    public bool AutoOrientation { get => _autoOrientation; set => _autoOrientation = value; }
    public bool FillFrameMode { get => _fillFrameMode; set => _fillFrameMode = value; }
    public int ManualRotationOffset { get => Volatile.Read(ref _manualRotationOffset); set => Volatile.Write(ref _manualRotationOffset, Nv12Transform.NormalizeRotationDegrees(value)); }
    public bool OutputMirrorEnabled { get => _outputMirrorEnabled; set => _outputMirrorEnabled = value; }

    public void SetPreviewEnabled(bool enabled)
    {
        _previewEnabled = enabled;
        if (!enabled)
        {
            Volatile.Write(ref _lastPreviewTick, 0);
        }
    }

    public bool SendStartRequest(string deviceId, string preset = "balanced", string facing = "back")
    {
        if (!_isDeviceAuthorized(deviceId)) return false;
        var reqId = Guid.NewGuid().ToString("N");
        var expiresAt = DateTimeOffset.UtcNow.AddSeconds(45);
        lock (_sessionGate)
        {
            _startRequestTimer?.Dispose();
            _startRequestId = reqId;
            _startRequestDeviceId = deviceId;
            _state = WebcamSessionState.WaitingForStream;
            _lastError = null;
            _startRequestTimer = new System.Threading.Timer(_ =>
            {
                bool timedOut = false;
                lock (_sessionGate)
                {
                    if (string.Equals(_startRequestId, reqId, StringComparison.Ordinal) &&
                        _registry.Current is null &&
                        _state == WebcamSessionState.WaitingForStream)
                    {
                        _state = WebcamSessionState.Standby;
                        _lastError = "Phone did not respond to webcam start request.";
                        _startRequestId = null;
                        _startRequestDeviceId = null;
                        timedOut = true;
                    }
                    _startRequestTimer?.Dispose();
                    _startRequestTimer = null;
                }
                if (timedOut)
                {
                    _log?.Invoke($"[Webcam] Start request {reqId[..8]} timed out after 45s.");
                    RaiseStatusChanged();
                }
            }, null, dueTime: TimeSpan.FromSeconds(45), period: Timeout.InfiniteTimeSpan);
        }
        RaiseStatusChanged();
        _log?.Invoke($"[Webcam] Sent start request {reqId[..8]} to '{deviceId}' ({preset}/{facing}).");
        var sent = _sendControlMessage(
            deviceId,
            WebcamProtocolConstants.StartRequest,
            new { requestId = reqId, preset, facing, expiresAtUtc = expiresAt },
            null);
        if (!sent)
        {
            lock (_sessionGate)
            {
                _startRequestTimer?.Dispose();
                _startRequestTimer = null;
                _startRequestId = null;
                _startRequestDeviceId = null;
                _state = WebcamSessionState.Standby;
                _lastError = "Could not reach phone. Check connection and try again.";
            }
            RaiseStatusChanged();
        }
        return sent;
    }

    public bool SendRemoteCommand(string command, string? value = null)
    {
        if (!WebcamProtocolConstants.IsSupportedRemoteCommand(command)) return false;
        var cur = _registry.Current;
        if (cur is null || !_isDeviceAuthorized(cur.DeviceId)) return false;

        var cmdId = Guid.NewGuid().ToString("N");
        return _sendControlMessage(
            cur.DeviceId,
            WebcamProtocolConstants.RemoteCommand,
            new
            {
                sessionId = cur.SessionId,
                commandId = cmdId,
                streamGeneration = cur.StreamGeneration,
                command,
                value
            },
            null);
    }

    public WebcamStatusSnapshot CurrentSnapshot
    {
        get
        {
            var cur = _registry.Current;
            var lastTicks = Volatile.Read(ref _lastDecodedTimestampTicks);
            var ageMs = lastTicks > 0
                ? (Stopwatch.GetTimestamp() - lastTicks) * 1000.0 / Stopwatch.Frequency
                : 0.0;
            var isStalled = lastTicks == 0 || ageMs > 2000.0;
            return new WebcamStatusSnapshot(
                State: _state,
                DeviceId: cur?.DeviceId,
                DeviceName: cur?.DeviceName,
                SessionId: cur?.SessionId,
                Width: Volatile.Read(ref _metrics.LastWidth),
                Height: Volatile.Read(ref _metrics.LastHeight),
                RotationDegrees: Volatile.Read(ref _metrics.LastRotationDegrees),
                ReceivedFps: isStalled ? 0.0 : Volatile.Read(ref _receivedFps),
                DecodedFps: isStalled ? 0.0 : Volatile.Read(ref _decodedFps),
                BitrateKbps: isStalled ? 0.0 : Volatile.Read(ref _bitrateKbps),
                PacketsReceived: Interlocked.Read(ref _metrics.PacketsReceived),
                FramesDecoded: Interlocked.Read(ref _framesDecoded),
                FramesDropped: Interlocked.Read(ref _framesDropped),
                InvalidPackets: Interlocked.Read(ref _metrics.InvalidPackets),
                LastFrameAgeMs: Math.Max(0.0, ageMs),
                LastError: _lastError);
        }
    }

    public void HandleControlMessage(string deviceId, string controlSessionId, string messageType, JsonElement? payload)
    {
        if (!_isDeviceAuthorized(deviceId))
        {
            return;
        }

        switch (messageType)
        {
            case WebcamProtocolConstants.SessionRequest:
                HandleSessionRequest(deviceId, controlSessionId, payload);
                break;
            case WebcamProtocolConstants.SessionStop:
                HandleSessionStop(deviceId, payload);
                break;
            case WebcamProtocolConstants.StartReject:
                HandleStartReject(payload);
                break;
            case WebcamProtocolConstants.RemoteCommandAck:
                HandleCommandAck(deviceId, payload);
                break;
            case WebcamProtocolConstants.RemoteState:
                HandleRemoteState(deviceId, payload);
                break;
        }
    }

    private void HandleStartReject(JsonElement? payload)
    {
        var reason = "Webcam request was declined on the phone.";
        if (payload is { ValueKind: JsonValueKind.Object } obj &&
            obj.TryGetProperty("reason", out var rEl) &&
            rEl.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(rEl.GetString()))
        {
            reason = rEl.GetString()!;
        }
        lock (_sessionGate)
        {
            _startRequestTimer?.Dispose();
            _startRequestTimer = null;
            _startRequestId = null;
            _startRequestDeviceId = null;
            _state = WebcamSessionState.Standby;
            _lastError = reason;
        }
        RaiseStatusChanged();
    }

    private void HandleCommandAck(string deviceId, JsonElement? payload)
    {
        var cur = _registry.Current;
        if (cur is null || !string.Equals(cur.DeviceId, deviceId, StringComparison.Ordinal)) return;
        if (payload is not { ValueKind: JsonValueKind.Object } obj) return;
        var sid = obj.TryGetProperty("sessionId", out var sEl) ? sEl.GetString() : null;
        if (!string.Equals(sid, cur.SessionId, StringComparison.Ordinal)) return;

        var ack = new WebcamCommandAck(
            SessionId: sid!,
            CommandId: obj.TryGetProperty("commandId", out var cEl) ? cEl.GetString() ?? "" : "",
            StreamGeneration: obj.TryGetProperty("streamGeneration", out var gEl) && gEl.TryGetUInt64(out var g) ? g : 0,
            Command: obj.TryGetProperty("command", out var cmdEl) ? cmdEl.GetString() ?? "" : "",
            Ok: obj.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True,
            AppliedValue: obj.TryGetProperty("appliedValue", out var vEl) ? vEl.GetString() : null,
            Error: obj.TryGetProperty("error", out var eEl) ? eEl.GetString() : null);

        if (!ack.Ok && !string.IsNullOrWhiteSpace(ack.Error))
        {
            lock (_sessionGate) { _lastError = ack.Error; }
            RaiseStatusChanged();
        }
        try { CommandAckReceived?.Invoke(ack); } catch { }
    }

    private void HandleRemoteState(string deviceId, JsonElement? payload)
    {
        var cur = _registry.Current;
        if (cur is null || !string.Equals(cur.DeviceId, deviceId, StringComparison.Ordinal)) return;
        if (payload is not { ValueKind: JsonValueKind.Object } obj) return;

        var sid = obj.TryGetProperty("sessionId", out var sEl) ? sEl.GetString() : null;
        if (!string.IsNullOrEmpty(sid) && !string.Equals(sid, cur.SessionId, StringComparison.Ordinal)) return;

        var rs = new WebcamRemoteState(
            SessionId: cur.SessionId,
            StreamGeneration: obj.TryGetProperty("streamGeneration", out var gEl) && gEl.TryGetUInt64(out var g) ? g : cur.StreamGeneration,
            State: obj.TryGetProperty("state", out var stEl) ? stEl.GetString() ?? "idle" : "idle",
            Facing: obj.TryGetProperty("facing", out var fEl) ? fEl.GetString() ?? "back" : "back",
            Preset: obj.TryGetProperty("preset", out var pEl) ? pEl.GetString() ?? "balanced" : "balanced",
            Width: obj.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var w) ? w : 0,
            Height: obj.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var h) ? h : 0,
            Fps: obj.TryGetProperty("fps", out var fpsEl) && fpsEl.TryGetInt32(out var fps) ? fps : 0,
            EncoderName: obj.TryGetProperty("encoderName", out var encEl) ? encEl.GetString() ?? "" : "",
            Zoom: obj.TryGetProperty("zoom", out var zEl) && zEl.TryGetDouble(out var z) ? z : 1.0,
            MinZoom: obj.TryGetProperty("minZoom", out var mzEl) && mzEl.TryGetDouble(out var mz) ? mz : 1.0,
            MaxZoom: obj.TryGetProperty("maxZoom", out var xzEl) && xzEl.TryGetDouble(out var xz) ? xz : 1.0,
            FlashSupported: obj.TryGetProperty("flashSupported", out var fsEl) && fsEl.ValueKind == JsonValueKind.True,
            FlashEnabled: obj.TryGetProperty("flashEnabled", out var feEl) && feEl.ValueKind == JsonValueKind.True,
            FocusSupported: obj.TryGetProperty("focusSupported", out var focEl) && focEl.ValueKind == JsonValueKind.True,
            FocusMode: obj.TryGetProperty("focusMode", out var fmEl) ? fmEl.GetString() ?? "continuous" : "continuous",
            Paused: obj.TryGetProperty("paused", out var paEl) && paEl.ValueKind == JsonValueKind.True);

        if (rs.Paused)
        {
            StartPauseKeepAlive();
        }
        else
        {
            StopPauseKeepAlive();
        }
        _remoteState = rs;
        try { RemoteStateChanged?.Invoke(rs); } catch { }
    }

    private void HandleSessionRequest(string deviceId, string controlSessionId, JsonElement? payload)
    {
        var width = 1280;
        var height = 720;
        var fps = 30;
        var deviceName = deviceId;

        if (payload is { ValueKind: JsonValueKind.Object } obj)
        {
            if (obj.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var w) && w > 0 && w <= WebcamBinaryProtocol.MaxWidth)
                width = w;
            if (obj.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var h) && h > 0 && h <= WebcamBinaryProtocol.MaxHeight)
                height = h;
            if (obj.TryGetProperty("fps", out var fEl) && fEl.TryGetInt32(out var f) && f is > 0 and <= 30)
                fps = f;
            if (obj.TryGetProperty("deviceName", out var nEl) && nEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nEl.GetString()))
                deviceName = nEl.GetString()!;
        }

        // Stop any prior webcam session cleanly before issuing a new one.
        StopCurrentSessionInternal(notifyPeer: false, reason: "Replaced by new webcam session.");

        var session = _registry.Authorize(deviceId, deviceName, width, height, fps, TimeSpan.FromMinutes(30));
        ResetCounters();
        lock (_sessionGate)
        {
            _state = WebcamSessionState.WaitingForStream;
            _lastError = null;
        }
        RaiseStatusChanged();

        var acceptPayload = new
        {
            sessionId = session.SessionId,
            sessionToken = session.SessionToken,
            wsPath = WebcamProtocolConstants.WebSocketVideoPath,
            streamGeneration = session.StreamGeneration,
            width = session.Width,
            height = session.Height,
            fps = session.Fps,
            expiresAtUtc = session.ExpiresAtUtc
        };
        _sendControlMessage(deviceId, WebcamProtocolConstants.SessionAccept, acceptPayload, controlSessionId);
        _log?.Invoke($"[Webcam] Authorized session for '{deviceName}' ({width}x{height}@{fps}).");
    }

    private void HandleSessionStop(string deviceId, JsonElement? payload)
    {
        var cur = _registry.Current;
        if (cur is null || !string.Equals(cur.DeviceId, deviceId, StringComparison.Ordinal))
        {
            return;
        }

        string? reqSessionId = null;
        if (payload is { ValueKind: JsonValueKind.Object } obj &&
            obj.TryGetProperty("sessionId", out var sEl) &&
            sEl.ValueKind == JsonValueKind.String)
        {
            reqSessionId = sEl.GetString();
        }
        if (!string.IsNullOrEmpty(reqSessionId) && !string.Equals(cur.SessionId, reqSessionId, StringComparison.Ordinal))
        {
            return;
        }

        StopCurrentSessionInternal(notifyPeer: false, reason: "Stopped by phone.");
        _log?.Invoke($"[Webcam] Session stopped by '{cur.DeviceName}'.");
    }

    public void StopSession(string reason = "Stopped on Windows.")
    {
        StopCurrentSessionInternal(notifyPeer: true, reason: reason);
        _log?.Invoke($"[Webcam] Session stopped: {reason}");
    }

    public void OnPeerConnected(string deviceId)
    {
        lock (_sessionGate)
        {
            if (string.Equals(_graceDeviceId, deviceId, StringComparison.Ordinal))
            {
                _disconnectGraceTimer?.Dispose();
                _disconnectGraceTimer = null;
                _graceDeviceId = null;
                _graceSessionId = null;
                _log?.Invoke($"[Webcam] Control channel reconnected for '{deviceId}'; keeping active webcam session.");
            }
        }
    }

    public void OnPeerDisconnected(string deviceId)
    {
        var cur = _registry.Current;
        if (cur is null || !string.Equals(cur.DeviceId, deviceId, StringComparison.Ordinal))
        {
            bool resetPending = false;
            lock (_sessionGate)
            {
                if (_registry.Current is null &&
                    _state == WebcamSessionState.WaitingForStream &&
                    string.Equals(_startRequestDeviceId, deviceId, StringComparison.Ordinal))
                {
                    _startRequestTimer?.Dispose();
                    _startRequestTimer = null;
                    _startRequestId = null;
                    _startRequestDeviceId = null;
                    _state = WebcamSessionState.Standby;
                    _lastError = "Phone disconnected.";
                    resetPending = true;
                }
            }
            if (resetPending)
            {
                _log?.Invoke($"[Webcam] Cleared pending start request because '{deviceId}' disconnected.");
                RaiseStatusChanged();
            }
            return;
        }

        // Allow a bounded 30s grace window for transient Wi-Fi control-channel reconnects
        // so Android's video recovery lease isn't killed with 401 Unauthorized.
        lock (_sessionGate)
        {
            _disconnectGraceTimer?.Dispose();
            _graceDeviceId = cur.DeviceId;
            _graceSessionId = cur.SessionId;
            _disconnectGraceTimer = new System.Threading.Timer(_ =>
            {
                bool shouldStop = false;
                string? devName = null;
                lock (_sessionGate)
                {
                    var latest = _registry.Current;
                    if (latest is not null &&
                        string.Equals(latest.DeviceId, _graceDeviceId, StringComparison.Ordinal) &&
                        string.Equals(latest.SessionId, _graceSessionId, StringComparison.Ordinal) &&
                        !_isDeviceAuthorized(latest.DeviceId))
                    {
                        shouldStop = true;
                        devName = latest.DeviceName;
                    }
                    _disconnectGraceTimer?.Dispose();
                    _disconnectGraceTimer = null;
                    _graceDeviceId = null;
                    _graceSessionId = null;
                }
                if (shouldStop)
                {
                    StopCurrentSessionInternal(notifyPeer: false, reason: "Phone disconnected.");
                    _log?.Invoke($"[Webcam] Session closed because '{devName}' did not reconnect within grace period.");
                }
            }, null, dueTime: TimeSpan.FromSeconds(30), period: Timeout.InfiniteTimeSpan);
        }
    }

    public void OnDeviceRevoked(string deviceId)
    {
        var cur = _registry.Current;
        if (cur is not null && string.Equals(cur.DeviceId, deviceId, StringComparison.Ordinal))
        {
            StopCurrentSessionInternal(notifyPeer: false, reason: "Device revoked.");
            _log?.Invoke($"[Webcam] Session revoked for device '{deviceId}'.");
        }
    }

    public async Task HandleWebSocketAsync(HttpContext context, CancellationToken hostStoppingToken)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // Credentials MUST be passed via request headers (never URL query strings / request logs).
        var sessionId = context.Request.Headers[SessionHeaderName].FirstOrDefault();
        var token = context.Request.Headers[TokenHeaderName].FirstOrDefault();

        if (!_registry.ValidateVideoToken(sessionId, token, out var session, out var rejectReason) || session is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            _log?.Invoke($"[Webcam] Rejected /ws/webcam connection: {rejectReason ?? "Unauthorized"}");
            return;
        }

        bool inGrace = false;
        lock (_sessionGate)
        {
            inGrace = _graceSessionId is not null && string.Equals(_graceSessionId, session.SessionId, StringComparison.Ordinal);
        }
        if (!inGrace && !_isDeviceAuthorized(session.DeviceId))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            _log?.Invoke("[Webcam] Rejected /ws/webcam connection: device is no longer trusted or connected.");
            return;
        }

        // Enforce a single active producer per webcam session, allowing a freshly authenticated
        // reconnect with valid session credentials to supersede a half-open stale socket.
        if (Interlocked.CompareExchange(ref _activeProducer, 1, 0) != 0)
        {
            CancellationTokenSource? staleCts;
            lock (_sessionGate)
            {
                staleCts = _activeSocketCts;
            }
            if (staleCts is not null)
            {
                try { staleCts.Cancel(); } catch { }
            }

            var waitedMs = 0;
            while (Interlocked.CompareExchange(ref _activeProducer, 1, 0) != 0)
            {
                if (waitedMs >= 2000 || hostStoppingToken.IsCancellationRequested || context.RequestAborted.IsCancellationRequested)
                {
                    context.Response.StatusCode = StatusCodes.Status409Conflict;
                    _log?.Invoke("[Webcam] Rejected duplicate /ws/webcam producer connection.");
                    return;
                }
                await Task.Delay(50, hostStoppingToken).ConfigureAwait(false);
                waitedMs += 50;
            }
        }

        using var socketCts = CancellationTokenSource.CreateLinkedTokenSource(hostStoppingToken, context.RequestAborted);
        lock (_sessionGate)
        {
            _activeSocketCts = socketCts;
        }

        WebSocket? ws = null;
        try
        {
            ws = await context.WebSockets.AcceptWebSocketAsync();
            StartDecodeWorker(session, socketCts.Token);
            lock (_sessionGate)
            {
                _state = WebcamSessionState.Streaming;
                _lastError = null;
            }
            RaiseStatusChanged();
            _log?.Invoke($"[Webcam] Live video socket connected for '{session.DeviceName}'.");

            await ReceiveLoopAsync(ws, session, socketCts.Token);
        }
        catch (OperationCanceledException)
        {
            // Normal stop/shutdown.
        }
        catch (WebSocketException ex)
        {
            lock (_sessionGate) { _lastError = ex.Message; }
            _log?.Invoke($"[Webcam] WebSocket error: {ex.Message}");
        }
        finally
        {
            await StopDecodeWorkerAsync();
            _publisher.Clear();

            if (ws is not null)
            {
                try
                {
                    if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    {
                        using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Webcam stream ended", closeCts.Token);
                    }
                }
                catch
                {
                    try { ws.Abort(); } catch { }
                }
                ws.Dispose();
            }

            lock (_sessionGate)
            {
                if (_activeSocketCts == socketCts) _activeSocketCts = null;
                if (_registry.Current is not null && string.Equals(_registry.Current.SessionId, session.SessionId, StringComparison.Ordinal))
                {
                    _state = WebcamSessionState.WaitingForStream;
                }
                else
                {
                    _state = WebcamSessionState.Standby;
                }
            }

            Interlocked.Exchange(ref _activeProducer, 0);
            RaiseStatusChanged();
            _log?.Invoke($"[Webcam] Video socket closed for '{session.DeviceName}'. Standby restored.");
        }
    }

    private async Task ReceiveLoopAsync(WebSocket ws, WebcamSessionRegistry.ActiveSession session, CancellationToken ct)
    {
        var receiveChunk = new byte[64 * 1024];
        using var messageStream = new MemoryStream(256 * 1024);
        ulong lastGeneration = session.StreamGeneration;
        ulong lastSequence = 0;
        long lastReceiveKeyframeReqTicks = 0;
        long lastExpiryRefreshTicks = Stopwatch.GetTimestamp();

        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            messageStream.SetLength(0);
            WebSocketReceiveResult result;
            var oversized = false;

            do
            {
                result = await ws.ReceiveAsync(new ArraySegment<byte>(receiveChunk), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }
                if (result.MessageType != WebSocketMessageType.Binary)
                {
                    Interlocked.Increment(ref _metrics.InvalidPackets);
                    continue;
                }
                if (messageStream.Length + result.Count > MaxBinaryMessageBytes)
                {
                    oversized = true;
                    break;
                }
                messageStream.Write(receiveChunk, 0, result.Count);
            }
            while (!result.EndOfMessage);

            if (oversized)
            {
                Interlocked.Increment(ref _metrics.InvalidPackets);
                _log?.Invoke("[Webcam] Closing /ws/webcam due to oversized binary message.");
                await ws.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "Oversized video packet", CancellationToken.None);
                return;
            }

            if (result.MessageType != WebSocketMessageType.Binary)
            {
                continue;
            }

            // Re-validate session & revocation on every packet (allow transient control reconnect
            // during the bounded grace window as long as device isn't revoked and token is valid).
            var current = _registry.Current;
            var inGrace = false;
            lock (_sessionGate)
            {
                inGrace = _graceSessionId is not null && string.Equals(_graceSessionId, session.SessionId, StringComparison.Ordinal);
            }
            if (current is null || !string.Equals(current.SessionId, session.SessionId, StringComparison.Ordinal) ||
                DateTimeOffset.UtcNow > current.ExpiresAtUtc || (!inGrace && !_isDeviceAuthorized(session.DeviceId)))
            {
                return;
            }

            if (!messageStream.TryGetBuffer(out var seg))
            {
                continue;
            }

            if (!WebcamBinaryProtocol.TryDecode(seg.AsSpan(), out var packet, out _) || packet is null)
            {
                Interlocked.Increment(ref _metrics.InvalidPackets);
                continue;
            }

            if (!_registry.ValidatePacketGeneration(session.SessionId, packet.StreamGeneration))
            {
                Interlocked.Increment(ref _metrics.StaleGenerationPackets);
                continue;
            }

            if (packet.StreamGeneration > lastGeneration)
            {
                lastGeneration = packet.StreamGeneration;
                lastSequence = 0;
            }

            if (packet.SequenceNumber <= lastSequence && lastSequence > 0)
            {
                // Reject replayed or out-of-order frame sequence within the same generation.
                Interlocked.Increment(ref _metrics.InvalidPackets);
                continue;
            }
            lastSequence = packet.SequenceNumber;

            _metrics.RecordValidPacket(packet);
            Interlocked.Increment(ref _windowReceived);
            Interlocked.Add(ref _windowBytes, seg.Count);

            // Sliding session token renewal every 5 minutes during active streaming so
            // long sessions (>30 min) can still reconnect after transient Wi-Fi drops.
            var refreshNowTicks = Stopwatch.GetTimestamp();
            if ((refreshNowTicks - lastExpiryRefreshTicks) >= Stopwatch.Frequency * 300L)
            {
                lastExpiryRefreshTicks = refreshNowTicks;
                _registry.RefreshExpiry(session.SessionId, TimeSpan.FromMinutes(30));
            }

            if (packet.IsEndOfStream)
            {
                return;
            }

            if (_decodeQueue is not null && !_decodeQueue.TryEnqueue(packet))
            {
                Interlocked.Increment(ref _framesDropped);
                if (!packet.IsCodecConfig && !packet.IsKeyFrame)
                {
                    RequestKeyframeThrottled(session, ref lastReceiveKeyframeReqTicks);
                }
            }
        }
    }

    private void StartDecodeWorker(WebcamSessionRegistry.ActiveSession session, CancellationToken ct)
    {
        var queue = new LowLatencyFrameQueue(DecodeQueueCapacity);
        _decodeQueue = queue;
        _decodeTask = Task.Run(() => DecodeWorkerLoopAsync(queue, session, ct), ct);
    }

    private async Task StopDecodeWorkerAsync()
    {
        _decodeQueue?.Complete();
        var task = _decodeTask;
        _decodeTask = null;
        _decodeQueue = null;
        if (task is not null)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
    }

    private async Task DecodeWorkerLoopAsync(
        LowLatencyFrameQueue queue,
        WebcamSessionRegistry.ActiveSession session,
        CancellationToken ct)
    {
        MfH264Decoder? decoder = null;
        try
        {
            decoder = new MfH264Decoder();
            if (!decoder.IsAvailable)
            {
                lock (_sessionGate) { _lastError = "Windows H.264 decoder (Nexus.H264Decoder.dll) could not be initialized."; }
                RaiseStatusChanged();
                return;
            }

            var nv12Buffer = new byte[WebcamFramePublisher.MaxPayloadBytes];
            var rotatedBuffer = new byte[WebcamFramePublisher.MaxPayloadBytes];
            byte[]? cachedCodecConfig = null;
            ulong currentGeneration = 0;
            ulong lastProcessedSeq = 0;
            bool waitingForKeyFrame = true;
            long lastKeyframeReqTicks = 0;
            long lastSeqGapLogTicks = 0;
            long lastDecodeErrLogTicks = 0;
            long lastStatsLogTicks = 0;
            long decTimeTicks = 0, xformTimeTicks = 0, prevTimeTicks = 0;
            int timingSamples = 0;
            bool firstDecodedLogged = false;
            long workerStartTicks = Stopwatch.GetTimestamp();

            while (await queue.WaitToReadAsync(ct))
            {
                while (queue.TryDequeue(out var packet))
                {
                    if (packet.StreamGeneration != currentGeneration)
                    {
                        decoder.Reset();
                        currentGeneration = packet.StreamGeneration;
                        lastProcessedSeq = 0;
                        cachedCodecConfig = null;
                        waitingForKeyFrame = true;
                    }

                    if (packet.IsCodecConfig)
                    {
                        lastProcessedSeq = packet.SequenceNumber;
                        cachedCodecConfig = packet.Payload.ToArray();
                        decoder.Decode(cachedCodecConfig, cachedCodecConfig.Length, packet.PresentationTimeUs * 10L, nv12Buffer, out _);
                        continue;
                    }

                    // Never feed dependent P-frames into H.264 after a sequence gap / queue drop.
                    if (!waitingForKeyFrame && !packet.IsKeyFrame && lastProcessedSeq > 0 && packet.SequenceNumber != lastProcessedSeq + 1)
                    {
                        Interlocked.Increment(ref _framesDropped);
                        var gapNow = Stopwatch.GetTimestamp();
                        if (lastSeqGapLogTicks == 0 || (gapNow - lastSeqGapLogTicks) >= Stopwatch.Frequency * 2)
                        {
                            lastSeqGapLogTicks = gapNow;
                            _log?.Invoke($"[Webcam] Seq gap ({lastProcessedSeq} -> {packet.SequenceNumber}); resetting decoder and requesting keyframe.");
                        }
                        decoder.Reset();
                        waitingForKeyFrame = true;
                        RequestKeyframeThrottled(session, ref lastKeyframeReqTicks);
                        continue;
                    }

                    if (waitingForKeyFrame && !packet.IsKeyFrame)
                    {
                        Interlocked.Increment(ref _framesDropped);
                        RequestKeyframeThrottled(session, ref lastKeyframeReqTicks);
                        continue;
                    }

                    lastProcessedSeq = packet.SequenceNumber;

                    byte[] decodeInput;
                    if (packet.IsKeyFrame && cachedCodecConfig is not null && cachedCodecConfig.Length > 0)
                    {
                        // Ensure SPS/PPS immediately precede the IDR frame for reliable recovery.
                        decodeInput = new byte[cachedCodecConfig.Length + packet.Payload.Length];
                        Buffer.BlockCopy(cachedCodecConfig, 0, decodeInput, 0, cachedCodecConfig.Length);
                        packet.Payload.Span.CopyTo(decodeInput.AsSpan(cachedCodecConfig.Length));
                        waitingForKeyFrame = false;
                    }
                    else
                    {
                        decodeInput = packet.Payload.ToArray();
                        if (packet.IsKeyFrame) waitingForKeyFrame = false;
                    }

                    var t0 = Stopwatch.GetTimestamp();
                    var rc = decoder.Decode(decodeInput, decodeInput.Length, packet.PresentationTimeUs * 10L, nv12Buffer, out var frame);
                    var t1 = Stopwatch.GetTimestamp();
                    decTimeTicks += (t1 - t0);
                    if (rc == 1 && frame.Width > 0 && frame.Height > 0)
                    {
                        var baseRot = _autoOrientation ? packet.RotationDegrees : 0;
                        var rot = Nv12Transform.NormalizeRotationDegrees(baseRot + Volatile.Read(ref _manualRotationOffset));
                        byte[] pubSource;
                        int pubW, pubH, pubStride, pubBytes;
                        if (rot == 0)
                        {
                            pubSource = nv12Buffer;
                            pubW = frame.Width;
                            pubH = frame.Height;
                            pubStride = frame.StrideBytes;
                            pubBytes = frame.PayloadBytes;
                        }
                        else if (Nv12Transform.RotateClockwise(
                            nv12Buffer,
                            frame.Width,
                            frame.Height,
                            frame.StrideBytes,
                            rot,
                            rotatedBuffer,
                            out pubW,
                            out pubH,
                            out pubStride,
                            out pubBytes))
                        {
                            pubSource = rotatedBuffer;
                        }
                        else
                        {
                            pubSource = nv12Buffer;
                            pubW = frame.Width;
                            pubH = frame.Height;
                            pubStride = frame.StrideBytes;
                            pubBytes = frame.PayloadBytes;
                        }

                        if (_outputMirrorEnabled)
                        {
                            Nv12Transform.MirrorNv12InPlace(pubSource.AsSpan(0, pubBytes), pubW, pubH, pubStride);
                        }

                        // Fill mode (default): produce a consistent 16:9 upright landscape frame
                        // (1920x1080 for >720p sources, 1280x720 for <=720p) without downscaling 1080p.
                        if (_fillFrameMode)
                        {
                            int targetW = Math.Max(pubW, pubH) >= 1920 ? 1920 : 1280;
                            int targetH = targetW == 1920 ? 1080 : 720;
                            if (pubW != targetW || pubH != targetH)
                            {
                                int targetBytes = targetW * targetH * 3 / 2;
                                if (_fillBuffer is null || _fillBuffer.Length < targetBytes)
                                {
                                    _fillBuffer = new byte[targetBytes];
                                }
                                if (Nv12Transform.CropAndScaleFillNv12(
                                        pubSource, pubW, pubH, pubStride,
                                        _fillBuffer, targetW, targetH))
                                {
                                    pubSource = _fillBuffer;
                                    pubW = targetW;
                                    pubH = targetH;
                                    pubStride = targetW;
                                    pubBytes = targetBytes;
                                }
                            }
                        }

                        // Pixels are now upright; record rotationDegrees = 0 so downstream never double-rotates.
                        if (_publisher.PublishNv12(
                                pubSource.AsSpan(0, pubBytes),
                                pubW,
                                pubH,
                                pubStride,
                                packet.StreamGeneration,
                                rotationDegrees: 0))
                        {
                            if (_remoteState.Paused)
                            {
                                StopPauseKeepAlive();
                                _remoteState = _remoteState with { Paused = false };
                                try { RemoteStateChanged?.Invoke(_remoteState); } catch { }
                            }
                            CacheLastAuthorizedFrame(pubSource.AsSpan(0, pubBytes), pubW, pubH, pubStride, pubBytes, packet.StreamGeneration);
                            Interlocked.Increment(ref _framesDecoded);
                            Interlocked.Increment(ref _windowDecoded);
                            Volatile.Write(ref _lastDecodedTimestampTicks, Stopwatch.GetTimestamp());
                            if (!_sessionStartedNotified)
                            {
                                _sessionStartedNotified = true;
                                try { PhoneSessionStarted?.Invoke(session.DeviceName); } catch { }
                            }
                            if (!firstDecodedLogged)
                            {
                                firstDecodedLogged = true;
                                var elapsedMs = (long)((Stopwatch.GetTimestamp() - workerStartTicks) * 1000.0 / Stopwatch.Frequency);
                                _log?.Invoke($"[Webcam] First decoded frame {pubW}x{pubH} (src {frame.Width}x{frame.Height}) in {elapsedMs}ms.");
                            }
                            var tPrev0 = Stopwatch.GetTimestamp();
                            xformTimeTicks += (tPrev0 - t1);
                            TryEmitPreviewFrame(pubSource.AsSpan(0, pubBytes), pubW, pubH, pubStride, packet.StreamGeneration);
                            prevTimeTicks += (Stopwatch.GetTimestamp() - tPrev0);
                            timingSamples++;
                        }
                    }
                    else if (rc < 0)
                    {
                        Interlocked.Increment(ref _framesDropped);
                        var errNow = Stopwatch.GetTimestamp();
                        if (lastDecodeErrLogTicks == 0 || (errNow - lastDecodeErrLogTicks) >= Stopwatch.Frequency * 2)
                        {
                            lastDecodeErrLogTicks = errNow;
                            _log?.Invoke($"[Webcam] Decoder returned rc={rc} (seq={packet.SequenceNumber}, key={packet.IsKeyFrame}, bytes={decodeInput.Length}); resetting decoder.");
                        }
                        decoder.Reset();
                        waitingForKeyFrame = true;
                        RequestKeyframeThrottled(session, ref lastKeyframeReqTicks);
                    }

                    UpdateBitrateWindow();
                    var statsNow = Stopwatch.GetTimestamp();
                    if (lastStatsLogTicks == 0)
                    {
                        lastStatsLogTicks = statsNow;
                    }
                    else if ((statsNow - lastStatsLogTicks) >= Stopwatch.Frequency * 5)
                    {
                        lastStatsLogTicks = statsNow;
                        double inv = timingSamples > 0 ? 1000.0 / (Stopwatch.Frequency * timingSamples) : 0.0;
                        _log?.Invoke($"[Webcam] Stats: recv={Volatile.Read(ref _receivedFps):F1}fps dec={Volatile.Read(ref _decodedFps):F1}fps drop={Interlocked.Read(ref _framesDropped)} kbps={Volatile.Read(ref _bitrateKbps):F0} avgMs(dec={decTimeTicks * inv:F1} xform={xformTimeTicks * inv:F1} prev={prevTimeTicks * inv:F1}).");
                        decTimeTicks = 0; xformTimeTicks = 0; prevTimeTicks = 0; timingSamples = 0;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            lock (_sessionGate) { _lastError = $"Decoder error: {ex.Message}"; }
            _log?.Invoke($"[Webcam] Decoder worker error: {ex.Message}");
        }
        finally
        {
            decoder?.Dispose();
            _publisher.Clear();
        }
    }

    private void RequestKeyframeThrottled(WebcamSessionRegistry.ActiveSession session, ref long lastReqTicks)
    {
        var now = Stopwatch.GetTimestamp();
        if (lastReqTicks == 0 || (now - lastReqTicks) > (Stopwatch.Frequency / 2))
        {
            lastReqTicks = now;
            _sendControlMessage(session.DeviceId, WebcamProtocolConstants.KeyframeRequest, new { sessionId = session.SessionId }, null);
        }
    }

    private long _lastStatusRaiseTicks;

    private void UpdateBitrateWindow()
    {
        var now = Stopwatch.GetTimestamp();
        var start = Volatile.Read(ref _windowStartTicks);
        if (start == 0)
        {
            Volatile.Write(ref _windowStartTicks, now);
            return;
        }
        var elapsedSec = (now - start) / (double)Stopwatch.Frequency;
        if (elapsedSec >= 0.5)
        {
            var rec = Interlocked.Read(ref _windowReceived);
            var dec = Interlocked.Read(ref _windowDecoded);
            var bytes = Interlocked.Read(ref _windowBytes);
            Volatile.Write(ref _receivedFps, rec / elapsedSec);
            Volatile.Write(ref _decodedFps, dec / elapsedSec);
            Volatile.Write(ref _bitrateKbps, (bytes * 8.0 / 1000.0) / elapsedSec);

            var lastRaise = Volatile.Read(ref _lastStatusRaiseTicks);
            if (lastRaise == 0 || (now - lastRaise) >= (Stopwatch.Frequency / 2))
            {
                Volatile.Write(ref _lastStatusRaiseTicks, now);
                RaiseStatusChanged();
            }

            if (elapsedSec >= 2.0)
            {
                Volatile.Write(ref _windowStartTicks, now);
                Interlocked.Exchange(ref _windowReceived, 0);
                Interlocked.Exchange(ref _windowDecoded, 0);
                Interlocked.Exchange(ref _windowBytes, 0);
            }
        }
    }

    private void StopCurrentSessionInternal(bool notifyPeer, string reason)
    {
        WebcamSessionRegistry.ActiveSession? prev;
        CancellationTokenSource? cts;
        lock (_sessionGate)
        {
            _disconnectGraceTimer?.Dispose();
            _disconnectGraceTimer = null;
            _startRequestTimer?.Dispose();
            _startRequestTimer = null;
            _startRequestId = null;
            _startRequestDeviceId = null;
            _graceDeviceId = null;
            _graceSessionId = null;
            prev = _registry.Current;
            _registry.Stop();
            cts = _activeSocketCts;
            _activeSocketCts = null;
            _state = WebcamSessionState.Standby;
            _lastError = null;
        }

        try { cts?.Cancel(); } catch { }
        ClearPausedFrameCache();
        _sessionStartedNotified = false;
        _publisher.Clear();
        _remoteState = new WebcamRemoteState();
        try { PreviewCleared?.Invoke(); } catch { }
        try { RemoteStateChanged?.Invoke(_remoteState); } catch { }

        if (notifyPeer && prev is not null)
        {
            _sendControlMessage(prev.DeviceId, WebcamProtocolConstants.SessionStop, new { sessionId = prev.SessionId, reason }, null);
        }
        RaiseStatusChanged();
    }

    private void CacheLastAuthorizedFrame(ReadOnlySpan<byte> nv12, int w, int h, int stride, int bytes, ulong gen)
    {
        if (bytes <= 0 || bytes > WebcamFramePublisher.MaxPayloadBytes) return;
        lock (_pauseLock)
        {
            if (_pausedFrameBuffer is null || _pausedFrameBuffer.Length < bytes)
            {
                _pausedFrameBuffer = new byte[Math.Max(bytes, 1280 * 720 * 3 / 2)];
            }
            nv12[..bytes].CopyTo(_pausedFrameBuffer);
            _pausedFrameW = w;
            _pausedFrameH = h;
            _pausedFrameStride = stride;
            _pausedFrameBytes = bytes;
            _pausedFrameGeneration = gen;
        }
    }

    private void StartPauseKeepAlive()
    {
        lock (_pauseLock)
        {
            if (_pausedFrameBuffer is null || _pausedFrameBytes <= 0) return;
            _pauseKeepAliveTimer ??= new System.Threading.Timer(_ =>
            {
                lock (_pauseLock)
                {
                    if (!_remoteState.Paused || _pausedFrameBuffer is null || _pausedFrameBytes <= 0 || _registry.Current is null)
                    {
                        return;
                    }
                    _publisher.PublishNv12(
                        _pausedFrameBuffer.AsSpan(0, _pausedFrameBytes),
                        _pausedFrameW,
                        _pausedFrameH,
                        _pausedFrameStride,
                        _pausedFrameGeneration,
                        rotationDegrees: 0);
                }
            }, null, dueTime: 0, period: 400);
        }
    }

    private void StopPauseKeepAlive()
    {
        lock (_pauseLock)
        {
            _pauseKeepAliveTimer?.Dispose();
            _pauseKeepAliveTimer = null;
        }
    }

    private void ClearPausedFrameCache()
    {
        lock (_pauseLock)
        {
            _pauseKeepAliveTimer?.Dispose();
            _pauseKeepAliveTimer = null;
            if (_pausedFrameBuffer is not null)
            {
                Array.Clear(_pausedFrameBuffer);
                _pausedFrameBuffer = null;
            }
            _pausedFrameW = 0;
            _pausedFrameH = 0;
            _pausedFrameStride = 0;
            _pausedFrameBytes = 0;
            _pausedFrameGeneration = 0;
        }
    }

    private void TryEmitPreviewFrame(ReadOnlySpan<byte> nv12, int width, int height, int stride, ulong generation)
    {
        if (!_previewEnabled) return;
        var handler = PreviewFrameReady;
        if (handler is null) return;

        var now = Stopwatch.GetTimestamp();
        var last = Volatile.Read(ref _lastPreviewTick);
        // Throttle desktop preview to ~15 fps to minimize UI-thread & CPU usage on 1080p.
        if (last > 0 && (now - last) < (Stopwatch.Frequency / 15)) return;
        Volatile.Write(ref _lastPreviewTick, now);

        var requiredBytes = width * height * 4;
        lock (_previewLock)
        {
            if (_previewBgraBuffer is null || _previewBgraBuffer.Length < requiredBytes)
            {
                _previewBgraBuffer = new byte[requiredBytes];
            }
            if (Nv12Transform.ConvertNv12ToBgra32(nv12, width, height, stride, _previewBgraBuffer, mirrorHorizontal: false))
            {
                handler(_previewBgraBuffer, width, height, generation);
            }
        }
    }

    private void ResetCounters()
    {
        Interlocked.Exchange(ref _metrics.PacketsReceived, 0);
        Interlocked.Exchange(ref _metrics.BytesReceived, 0);
        Interlocked.Exchange(ref _metrics.CodecConfigPackets, 0);
        Interlocked.Exchange(ref _metrics.KeyFramePackets, 0);
        Interlocked.Exchange(ref _metrics.InvalidPackets, 0);
        Interlocked.Exchange(ref _metrics.StaleGenerationPackets, 0);
        Interlocked.Exchange(ref _framesDecoded, 0);
        Interlocked.Exchange(ref _framesDropped, 0);
        Volatile.Write(ref _lastDecodedTimestampTicks, 0);
        Volatile.Write(ref _windowStartTicks, 0);
        Interlocked.Exchange(ref _windowReceived, 0);
        Interlocked.Exchange(ref _windowDecoded, 0);
        Interlocked.Exchange(ref _windowBytes, 0);
        Volatile.Write(ref _receivedFps, 0);
        Volatile.Write(ref _decodedFps, 0);
        Volatile.Write(ref _bitrateKbps, 0);
    }

    private void RaiseStatusChanged()
    {
        var handler = StatusChanged;
        if (handler is not null)
        {
            try { handler(CurrentSnapshot); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopCurrentSessionInternal(notifyPeer: false, reason: "Service disposed.");
        _publisher.Dispose();
    }

    /// <summary>
    /// Keyframe-aware bounded video queue:
    /// - Never drops an older P-frame silently while keeping newer P-frames (prevents macroblock smear).
    /// - Flushes stale queued frames when a fresh KeyFrame arrives (snaps latency back to 0ms).
    /// - On P-frame overflow, enters resync mode until the next KeyFrame.
    /// </summary>
    private sealed class LowLatencyFrameQueue
    {
        private readonly int _capacity;
        private readonly object _lock = new();
        private readonly Queue<WebcamBinaryProtocol.FramePacket> _queue = new();
        private readonly SemaphoreSlim _signal = new(0);
        private bool _completed;
        private bool _resyncNeeded;

        public LowLatencyFrameQueue(int capacity)
        {
            _capacity = Math.Max(2, capacity);
        }

        public bool TryEnqueue(WebcamBinaryProtocol.FramePacket packet)
        {
            lock (_lock)
            {
                if (_completed) return false;

                if (packet.IsCodecConfig)
                {
                    var wasEmpty = _queue.Count == 0;
                    _queue.Enqueue(packet);
                    if (wasEmpty) _signal.Release();
                    return true;
                }

                if (packet.IsKeyFrame)
                {
                    // Flush stale queued delta/old frames when a fresh keyframe arrives so latency stays near 0.
                    if (_queue.Count >= 2)
                    {
                        var preservedConfigs = new List<WebcamBinaryProtocol.FramePacket>(1);
                        while (_queue.Count > 0)
                        {
                            var item = _queue.Dequeue();
                            if (item.IsCodecConfig) preservedConfigs.Add(item);
                        }
                        foreach (var cfg in preservedConfigs)
                        {
                            _queue.Enqueue(cfg);
                        }
                    }
                    _resyncNeeded = false;
                    var wasEmpty = _queue.Count == 0;
                    _queue.Enqueue(packet);
                    if (wasEmpty) _signal.Release();
                    return true;
                }

                if (_resyncNeeded || _queue.Count >= _capacity)
                {
                    _resyncNeeded = true;
                    return false;
                }

                var emptyBefore = _queue.Count == 0;
                _queue.Enqueue(packet);
                if (emptyBefore) _signal.Release();
                return true;
            }
        }

        public async ValueTask<bool> WaitToReadAsync(CancellationToken ct)
        {
            while (true)
            {
                lock (_lock)
                {
                    if (_queue.Count > 0) return true;
                    if (_completed) return false;
                }
                await _signal.WaitAsync(ct).ConfigureAwait(false);
            }
        }

        public bool TryDequeue(out WebcamBinaryProtocol.FramePacket packet)
        {
            lock (_lock)
            {
                if (_queue.Count > 0)
                {
                    packet = _queue.Dequeue();
                    return true;
                }
                packet = default!;
                return false;
            }
        }

        public void Complete()
        {
            lock (_lock)
            {
                if (_completed) return;
                _completed = true;
                _signal.Release();
            }
        }
    }
}
