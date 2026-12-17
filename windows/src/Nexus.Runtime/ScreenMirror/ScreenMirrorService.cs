using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using Nexus.Core.Protocol;
using Nexus.Runtime.Audio;
using Nexus.Runtime.Webcam;

namespace Nexus.Runtime.ScreenMirror;

public enum ScreenMirrorState
{
    Standby,
    WaitingForApproval,
    Streaming,
    Error
}

public sealed record ScreenMirrorStatusSnapshot(
    ScreenMirrorState State,
    string? DeviceId,
    string? SessionId,
    int Width,
    int Height,
    double DecodedFps,
    double BitrateKbps,
    string? StatusMessage,
    bool IsAudioStreaming = false,
    bool IsAudioMuted = false);

[SupportedOSPlatform("windows")]
public sealed class ScreenMirrorService : IDisposable
{
    public const int MaxBinaryMessageBytes = ScreenMirrorBinaryProtocol.HeaderSizeBytes + ScreenMirrorBinaryProtocol.MaxPayloadBytes;

    private readonly Func<string, string, object, string?, bool> _sendControlMessage;
    private readonly Func<string, bool> _isDeviceAuthorized;
    private readonly Action<string>? _log;

    private readonly object _gate = new();
    private string? _activeDeviceId;
    private string? _activeSessionId;
    private string? _activeToken;
    private ulong _activeGeneration;
    private int _width;
    private int _height;
    private ScreenMirrorState _state = ScreenMirrorState.Standby;
    private string? _statusMessage = "Ready to mirror phone screen";
    private CancellationTokenSource? _socketCts;
    private TaskCompletionSource<bool>? _sessionAcceptWaiter;
    private Channel<WebcamBinaryProtocol.FramePacket>? _decodeChannel;
    private Task? _decodeTask;
    private bool _disposed;

    private double _decodedFps;
    private double _bitrateKbps;
    private bool _audioStreaming;
    private bool _audioMuted;
    private long _windowStartTicks;
    private long _windowDecoded;
    private long _windowBytes;
    private readonly object _previewLock = new();
    private byte[]? _previewBgraBuffer;

    public event Action<ScreenMirrorStatusSnapshot>? StatusChanged;
    public event Action<byte[], int, int, ulong>? PreviewFrameReady;
    public event Action? PreviewCleared;

    public ScreenMirrorService(
        Func<string, string, object, string?, bool> sendControlMessage,
        Func<string, bool> isDeviceAuthorized,
        Action<string>? log = null)
    {
        _sendControlMessage = sendControlMessage;
        _isDeviceAuthorized = isDeviceAuthorized;
        _log = log;
    }

    public ScreenMirrorStatusSnapshot CurrentSnapshot
    {
        get
        {
            lock (_gate)
            {
                return new ScreenMirrorStatusSnapshot(
                    _state,
                    _activeDeviceId,
                    _activeSessionId,
                    _width,
                    _height,
                    Volatile.Read(ref _decodedFps),
                    Volatile.Read(ref _bitrateKbps),
                    _statusMessage,
                    Volatile.Read(ref _audioStreaming),
                    Volatile.Read(ref _audioMuted));
            }
        }
    }

    public bool RequestStartFromWindows(string deviceId, int maxLongEdge = 1280, int targetFps = 30, int bitrateBps = 4_000_000)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || !_isDeviceAuthorized(deviceId))
        {
            return false;
        }
        lock (_gate)
        {
            if (_disposed) return false;
            _activeDeviceId = deviceId;
            _state = ScreenMirrorState.WaitingForApproval;
            _statusMessage = "Check your phone to allow screen capture...";
            _sessionAcceptWaiter?.TrySetResult(false);
            _sessionAcceptWaiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        RaiseStatusChanged();

        var sent = _sendControlMessage(deviceId, MessageTypes.ScreenMirrorStartRequest,
            new ScreenMirrorStartRequestPayload(deviceId, maxLongEdge, targetFps, bitrateBps), null);
        if (!sent)
        {
            lock (_gate)
            {
                _state = ScreenMirrorState.Standby;
                _statusMessage = "Could not reach phone.";
            }
            RaiseStatusChanged();
        }
        return sent;
    }

    public void StopSession(string reason = "Stopped on Windows.")
    {
        string? devId;
        string? sid;
        CancellationTokenSource? cts;
        TaskCompletionSource<bool>? waiter;
        lock (_gate)
        {
            devId = _activeDeviceId;
            sid = _activeSessionId;
            cts = _socketCts;
            waiter = _sessionAcceptWaiter;
            _sessionAcceptWaiter = null;
            _socketCts = null;
            _activeDeviceId = null;
            _activeSessionId = null;
            _activeToken = null;
            _width = 0;
            _height = 0;
            _state = ScreenMirrorState.Standby;
            _statusMessage = reason;
        }

        try { waiter?.TrySetResult(false); } catch { }
        try { cts?.Cancel(); } catch { }
        Volatile.Write(ref _decodedFps, 0);
        Volatile.Write(ref _bitrateKbps, 0);
        try { PreviewCleared?.Invoke(); } catch { }
        if (devId is not null && sid is not null)
        {
            _sendControlMessage(devId, MessageTypes.ScreenMirrorSessionStop, new ScreenMirrorSessionStopPayload(sid, reason), null);
        }
        RaiseStatusChanged();
    }

    public void SetAudioMuted(bool muted)
    {
        if (Volatile.Read(ref _audioMuted) == muted) return;
        Volatile.Write(ref _audioMuted, muted);
        RaiseStatusChanged();
    }

    public void OnPeerDisconnected(string deviceId)
    {
        bool match;
        lock (_gate) { match = string.Equals(_activeDeviceId, deviceId, StringComparison.Ordinal); }
        if (match) StopSession("Phone disconnected.");
    }

    public void OnDeviceRevoked(string deviceId) => OnPeerDisconnected(deviceId);

    public void HandleControlMessage(string deviceId, string sessionId, string messageType, JsonElement? payload)
    {
        switch (messageType)
        {
            case MessageTypes.ScreenMirrorSessionAccept:
            {
                ScreenMirrorSessionAcceptPayload? acc;
                try { acc = payload?.Deserialize<ScreenMirrorSessionAcceptPayload>(ProtocolJson.Options); }
                catch { return; }
                if (acc is null || string.IsNullOrWhiteSpace(acc.SessionId) || string.IsNullOrWhiteSpace(acc.Token)) return;

                CancellationTokenSource? prevCts;
                TaskCompletionSource<bool>? waiter;
                lock (_gate)
                {
                    if (_disposed) return;
                    prevCts = _socketCts;
                    waiter = _sessionAcceptWaiter;
                    _sessionAcceptWaiter = null;
                    _socketCts = null;
                    _activeDeviceId = deviceId;
                    _activeSessionId = acc.SessionId;
                    _activeToken = acc.Token;
                    _activeGeneration = (ulong)Math.Max(1, acc.StreamGeneration);
                    _width = acc.Width;
                    _height = acc.Height;
                    _state = ScreenMirrorState.Streaming;
                    _statusMessage = $"Connecting video {acc.Width}x{acc.Height}...";
                }
                try { waiter?.TrySetResult(true); } catch { }
                try { prevCts?.Cancel(); } catch { }
                RaiseStatusChanged();
                break;
            }

            case MessageTypes.ScreenMirrorSessionReject:
            {
                ScreenMirrorSessionRejectPayload? rej;
                try { rej = payload?.Deserialize<ScreenMirrorSessionRejectPayload>(ProtocolJson.Options); }
                catch { return; }
                TaskCompletionSource<bool>? waiter;
                lock (_gate)
                {
                    if (!string.Equals(_activeDeviceId, deviceId, StringComparison.Ordinal)) return;
                    waiter = _sessionAcceptWaiter;
                    _sessionAcceptWaiter = null;
                    _state = ScreenMirrorState.Standby;
                    _activeSessionId = null;
                    _activeToken = null;
                    _statusMessage = rej?.Message ?? "Screen capture declined on phone.";
                }
                try { waiter?.TrySetResult(false); } catch { }
                RaiseStatusChanged();
                break;
            }

            case MessageTypes.ScreenMirrorSessionStop:
            {
                ScreenMirrorSessionStopPayload? stop;
                try { stop = payload?.Deserialize<ScreenMirrorSessionStopPayload>(ProtocolJson.Options); }
                catch { return; }
                if (stop is null) return;
                bool matches;
                lock (_gate) { matches = string.Equals(_activeSessionId, stop.SessionId, StringComparison.Ordinal); }
                if (matches) StopSession(stop.Reason);
                break;
            }

            case MessageTypes.ScreenMirrorState:
            {
                ScreenMirrorStatePayload? st;
                try { st = payload?.Deserialize<ScreenMirrorStatePayload>(ProtocolJson.Options); }
                catch { return; }
                if (st is null) return;
                lock (_gate)
                {
                    if (!string.Equals(_activeSessionId, st.SessionId, StringComparison.Ordinal)) return;
                    if (st.State == "error")
                    {
                        _state = ScreenMirrorState.Error;
                        _statusMessage = st.Reason ?? "Phone screen mirror error.";
                    }
                    else if (st.State == "idle")
                    {
                        _state = ScreenMirrorState.Standby;
                        _statusMessage = st.Reason ?? "Stopped.";
                    }
                    else if (st.State == "streaming")
                    {
                        _state = ScreenMirrorState.Streaming;
                        if (st.Width > 0 && st.Height > 0)
                        {
                            _width = st.Width;
                            _height = st.Height;
                        }
                        _statusMessage = $"Live {(_width > 0 ? $"{_width}x{_height}" : "stream")}";
                    }
                }
                RaiseStatusChanged();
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

        var reqSession = context.Request.Headers[ScreenMirrorProtocolConstants.HeaderSession].ToString();
        var reqToken = context.Request.Headers[ScreenMirrorProtocolConstants.HeaderToken].ToString();

        string? deviceId;
        string? expectedSession;
        string? expectedToken;
        TaskCompletionSource<bool>? pendingWaiter = null;
        lock (_gate)
        {
            deviceId = _activeDeviceId;
            expectedSession = _activeSessionId;
            expectedToken = _activeToken;
            if ((string.IsNullOrWhiteSpace(expectedSession) || !string.Equals(reqSession, expectedSession, StringComparison.Ordinal))
                && _state == ScreenMirrorState.WaitingForApproval
                && _sessionAcceptWaiter is not null)
            {
                pendingWaiter = _sessionAcceptWaiter;
            }
        }

        // Handle rare race where /ws/screen upgrade hits Kestrel a few ms before Accept control JSON is dispatched.
        if (pendingWaiter is not null)
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(hostCt);
            waitCts.CancelAfter(TimeSpan.FromMilliseconds(1500));
            try
            {
                await pendingWaiter.Task.WaitAsync(waitCts.Token);
            }
            catch (OperationCanceledException) { }

            lock (_gate)
            {
                deviceId = _activeDeviceId;
                expectedSession = _activeSessionId;
                expectedToken = _activeToken;
            }
        }

        if (string.IsNullOrWhiteSpace(deviceId) ||
            string.IsNullOrWhiteSpace(expectedSession) ||
            string.IsNullOrWhiteSpace(expectedToken) ||
            !string.Equals(reqSession, expectedSession, StringComparison.Ordinal) ||
            !FixedTimeTokenEquals(reqToken, expectedToken) ||
            !_isDeviceAuthorized(deviceId))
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
            _state = ScreenMirrorState.Streaming;
            _statusMessage = $"Streaming {_width}x{_height}";
        }
        RaiseStatusChanged();

        var channel = Channel.CreateBounded<WebcamBinaryProtocol.FramePacket>(new BoundedChannelOptions(30)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true
        });
        _decodeChannel = channel;
        _decodeTask = Task.Run(() => DecodeLoopAsync(channel.Reader, deviceId, expectedSession, socketCts.Token), socketCts.Token);
        WasapiAudioBridge.PcmPlayer? audioPlayer = null;
        Volatile.Write(ref _audioStreaming, false);

        try
        {
            var chunk = new byte[64 * 1024];
            using var ms = new MemoryStream(256 * 1024);
            while (!socketCts.Token.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult res;
                var oversized = false;
                do
                {
                    res = await ws.ReceiveAsync(new ArraySegment<byte>(chunk), socketCts.Token);
                    if (res.MessageType == WebSocketMessageType.Close) return;
                    if (res.MessageType != WebSocketMessageType.Binary) continue;
                    if (ms.Length + res.Count > MaxBinaryMessageBytes) { oversized = true; break; }
                    ms.Write(chunk, 0, res.Count);
                } while (!res.EndOfMessage);

                if (oversized)
                {
                    await ws.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "Frame exceeds limit", CancellationToken.None);
                    return;
                }
                if (res.MessageType != WebSocketMessageType.Binary || ms.Length == 0) continue;

                var buf = ms.GetBuffer().AsSpan(0, (int)ms.Length);
                if (AudioBridgeCodec.TryParsePacket(buf, out var audioHdr, out var pcm) &&
                    audioHdr.Direction == AudioBridgeProtocolConstants.DirectionPhoneToPc)
                {
                    Interlocked.Add(ref _windowBytes, audioHdr.PayloadBytes);
                    if (!Volatile.Read(ref _audioStreaming))
                    {
                        Volatile.Write(ref _audioStreaming, true);
                        RaiseStatusChanged();
                    }
                    audioPlayer ??= new WasapiAudioBridge.PcmPlayer(_log);
                    if (!Volatile.Read(ref _audioMuted))
                    {
                        audioPlayer.Enqueue(pcm);
                    }
                }
                else if (ScreenMirrorBinaryProtocol.TryDecode(buf, out var packet, out _) && packet is not null)
                {
                    Interlocked.Add(ref _windowBytes, packet.Payload.Length);
                    channel.Writer.TryWrite(packet);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log?.Invoke($"[ScreenMirror] /ws/screen error: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _audioStreaming, false);
            try { audioPlayer?.Dispose(); } catch { }
            channel.Writer.TryComplete();
            if (_decodeTask is not null)
            {
                try { await _decodeTask; } catch { }
                _decodeTask = null;
            }
            lock (_gate)
            {
                if (_socketCts == socketCts)
                {
                    _socketCts = null;
                    if (_state == ScreenMirrorState.Streaming)
                    {
                        _state = ScreenMirrorState.Standby;
                        _statusMessage = "Stream ended";
                    }
                }
            }
            try { PreviewCleared?.Invoke(); } catch { }
            RaiseStatusChanged();
        }
    }

    private async Task DecodeLoopAsync(ChannelReader<WebcamBinaryProtocol.FramePacket> reader, string deviceId, string sessionId, CancellationToken ct)
    {
        MfH264Decoder? decoder = null;
        var nv12Buffer = new byte[ScreenMirrorProtocolConstants.MaxWidth * ScreenMirrorProtocolConstants.MaxHeight * 3 / 2];
        byte[]? cachedCodecConfig = null;
        var waitingForKeyframe = true;
        var keyframeRequestedTicks = 0L;

        try
        {
            decoder = new MfH264Decoder();
            await foreach (var packet in reader.ReadAllAsync(ct))
            {
                if (packet.IsCodecConfig)
                {
                    cachedCodecConfig = packet.Payload.ToArray();
                    decoder.Decode(cachedCodecConfig, cachedCodecConfig.Length, packet.PresentationTimeUs * 10L, nv12Buffer, out _);
                    if (!packet.IsKeyFrame) continue;
                }
                if (waitingForKeyframe && !packet.IsKeyFrame)
                {
                    var now = Stopwatch.GetTimestamp();
                    if (keyframeRequestedTicks == 0 || (now - keyframeRequestedTicks) > Stopwatch.Frequency)
                    {
                        keyframeRequestedTicks = now;
                        _sendControlMessage(deviceId, MessageTypes.ScreenMirrorKeyframeRequest,
                            new ScreenMirrorKeyframeRequestPayload(sessionId, packet.StreamGeneration), null);
                    }
                    continue;
                }

                byte[] decodeInput;
                if (packet.IsKeyFrame && cachedCodecConfig is not null && cachedCodecConfig.Length > 0)
                {
                    decodeInput = new byte[cachedCodecConfig.Length + packet.Payload.Length];
                    Buffer.BlockCopy(cachedCodecConfig, 0, decodeInput, 0, cachedCodecConfig.Length);
                    packet.Payload.Span.CopyTo(decodeInput.AsSpan(cachedCodecConfig.Length));
                    waitingForKeyframe = false;
                }
                else
                {
                    decodeInput = packet.Payload.ToArray();
                    if (packet.IsKeyFrame) waitingForKeyframe = false;
                }

                var rc = decoder.Decode(decodeInput, decodeInput.Length, packet.PresentationTimeUs * 10L, nv12Buffer, out var frame);
                if (rc == 1 && frame.Width > 0 && frame.Height > 0 && frame.PayloadBytes > 0)
                {
                    var neededBgra = frame.Width * frame.Height * 4;
                    var handler = PreviewFrameReady;
                    if (handler is not null)
                    {
                        lock (_previewLock)
                        {
                            if (_previewBgraBuffer is null || _previewBgraBuffer.Length < neededBgra)
                            {
                                _previewBgraBuffer = new byte[neededBgra];
                            }
                            if (Nv12Transform.ConvertNv12ToBgra32(nv12Buffer.AsSpan(0, frame.PayloadBytes), frame.Width, frame.Height, frame.StrideBytes, _previewBgraBuffer, mirrorHorizontal: false))
                            {
                                handler(_previewBgraBuffer, frame.Width, frame.Height, packet.StreamGeneration);
                            }
                        }
                    }

                    Interlocked.Increment(ref _windowDecoded);
                    UpdateBitrateWindow(frame.Width, frame.Height);
                }
                else if (rc < 0)
                {
                    decoder.Reset();
                    waitingForKeyframe = true;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log?.Invoke($"[ScreenMirror] Decoder error: {ex.Message}");
            lock (_gate)
            {
                if (_state != ScreenMirrorState.Standby)
                {
                    _state = ScreenMirrorState.Error;
                    _statusMessage = $"Decoder error: {ex.Message}";
                }
            }
            RaiseStatusChanged();
        }
        finally
        {
            decoder?.Dispose();
        }
    }

    private void UpdateBitrateWindow(int w, int h)
    {
        var now = Stopwatch.GetTimestamp();
        var start = Volatile.Read(ref _windowStartTicks);
        if (start == 0)
        {
            Volatile.Write(ref _windowStartTicks, now);
            return;
        }
        var elapsed = (now - start) / (double)Stopwatch.Frequency;
        if (elapsed >= 0.5)
        {
            var dec = Interlocked.Read(ref _windowDecoded);
            var bytes = Interlocked.Read(ref _windowBytes);
            Volatile.Write(ref _decodedFps, dec / elapsed);
            Volatile.Write(ref _bitrateKbps, (bytes * 8.0 / 1000.0) / elapsed);
            lock (_gate)
            {
                if (_state == ScreenMirrorState.Streaming)
                {
                    _width = w;
                    _height = h;
                    _statusMessage = $"Live {w}x{h} • {Volatile.Read(ref _decodedFps):0} fps";
                }
            }
            RaiseStatusChanged();
            if (elapsed >= 2.0)
            {
                Volatile.Write(ref _windowStartTicks, now);
                Interlocked.Exchange(ref _windowDecoded, 0);
                Interlocked.Exchange(ref _windowBytes, 0);
            }
        }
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopSession("Screen mirror service disposed.");
    }
}
