using System.Buffers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using Nexus.Core.Protocol;

namespace Nexus.Runtime.Audio;

public sealed record AudioBridgeStatusSnapshot(
    bool IsActive,
    string? Mode,
    string? DeviceId,
    bool SocketConnected,
    string? LastError);

/// <summary>
/// Manages real-time bidirectional PCM audio streaming between Windows and Android
/// over the authenticated /ws/audio WebSocket endpoint.
/// </summary>
public sealed class AudioBridgeService : IDisposable
{
    private readonly Func<string, string, object, string?, bool> _sendControlMessage;
    private readonly Func<string, bool> _isDeviceAuthorized;
    private readonly Action<string>? _log;
    private readonly object _gate = new();

    private string? _sessionId;
    private string? _token;
    private string? _deviceId;
    private string? _mode;
    private string? _lastError;
    private bool _socketConnected;
    private bool _disposed;

    private CancellationTokenSource? _activeSocketCts;
    private WasapiAudioBridge.LoopbackCapturer? _capturer;
    private WasapiAudioBridge.PcmPlayer? _player;
    private uint _sendSequence;

    public event Action<AudioBridgeStatusSnapshot>? StatusChanged;

    public AudioBridgeService(
        Func<string, string, object, string?, bool> sendControlMessage,
        Func<string, bool> isDeviceAuthorized,
        Action<string>? log = null)
    {
        _sendControlMessage = sendControlMessage ?? throw new ArgumentNullException(nameof(sendControlMessage));
        _isDeviceAuthorized = isDeviceAuthorized ?? throw new ArgumentNullException(nameof(isDeviceAuthorized));
        _log = log;
    }

    public AudioBridgeStatusSnapshot GetStatusSnapshot()
    {
        lock (_gate)
        {
            return new AudioBridgeStatusSnapshot(
                IsActive: _sessionId is not null,
                Mode: _mode,
                DeviceId: _deviceId,
                SocketConnected: _socketConnected,
                LastError: _lastError);
        }
    }

    public bool StartSession(string deviceId, string mode, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(deviceId) || !_isDeviceAuthorized(deviceId))
        {
            error = "Device is not connected or not authorized.";
            return false;
        }

        if (!AudioBridgeProtocolConstants.IsSupportedMode(mode))
        {
            error = "Unsupported audio mode.";
            return false;
        }

        string sessionId;
        string token;
        lock (_gate)
        {
            if (_disposed)
            {
                error = "Audio service is disposed.";
                return false;
            }

            StopSessionLocked(sendStopToPeer: true, reason: "replaced", errorMessage: null);

            sessionId = Guid.NewGuid().ToString("N");
            token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            _sessionId = sessionId;
            _token = token;
            _deviceId = deviceId;
            _mode = mode;
            _lastError = null;
            _socketConnected = false;
            _sendSequence = 0;
        }

        var sent = _sendControlMessage(
            deviceId,
            AudioBridgeProtocolConstants.MsgSessionRequest,
            new
            {
                sessionId,
                token,
                mode,
                sampleRate = AudioBridgeProtocolConstants.SampleRate,
                channels = AudioBridgeProtocolConstants.Channels
            },
            null);

        if (!sent)
        {
            lock (_gate)
            {
                StopSessionLocked(sendStopToPeer: false, reason: "send_failed", errorMessage: "Failed to reach phone.");
            }
            error = "Failed to send audio session request to phone.";
            NotifyStatusChanged();
            return false;
        }

        _log?.Invoke($"[Audio] Requested {mode} session {sessionId[..8]} for device {deviceId}");
        NotifyStatusChanged();
        return true;
    }

    public void StopSession(bool sendStopToPeer = true, string? reason = null)
    {
        lock (_gate)
        {
            if (_sessionId is null && _capturer is null && _player is null) return;
            StopSessionLocked(sendStopToPeer, reason, errorMessage: null);
        }
        NotifyStatusChanged();
    }

    public void OnPeerDisconnected(string deviceId)
    {
        var changed = false;
        lock (_gate)
        {
            if (string.Equals(_deviceId, deviceId, StringComparison.Ordinal))
            {
                StopSessionLocked(sendStopToPeer: false, reason: "disconnected", errorMessage: null);
                changed = true;
            }
        }
        if (changed) NotifyStatusChanged();
    }

    public void HandleControlMessage(string deviceId, string messageType, JsonElement payload)
    {
        if (messageType == AudioBridgeProtocolConstants.MsgClientRequest)
        {
            HandleClientRequest(deviceId, payload);
            return;
        }

        var changed = false;
        lock (_gate)
        {
            if (!string.Equals(_deviceId, deviceId, StringComparison.Ordinal) || _sessionId is null)
                return;

            var msgSessionId = payload.TryGetProperty("sessionId", out var sidEl) ? sidEl.GetString() : null;
            if (!string.IsNullOrEmpty(msgSessionId) && !string.Equals(msgSessionId, _sessionId, StringComparison.Ordinal))
                return;

            switch (messageType)
            {
                case AudioBridgeProtocolConstants.MsgSessionAccept:
                    _log?.Invoke($"[Audio] Phone accepted {_mode} session {_sessionId[..8]}");
                    SendPeerState(deviceId, "streaming", _mode, _sessionId, null);
                    break;

                case AudioBridgeProtocolConstants.MsgSessionStop:
                {
                    var err = payload.TryGetProperty("error", out var errEl) ? errEl.GetString() : null;
                    _log?.Invoke($"[Audio] Phone stopped session {_sessionId[..8]} ({err ?? "normal"})");
                    StopSessionLocked(sendStopToPeer: false, reason: "peer_stopped", errorMessage: err);
                    changed = true;
                    break;
                }

                case AudioBridgeProtocolConstants.MsgState:
                {
                    var state = payload.TryGetProperty("state", out var stEl) ? stEl.GetString() : null;
                    if (state is "stopped" or "denied" or "error")
                    {
                        var err = payload.TryGetProperty("error", out var errEl) ? errEl.GetString() : null;
                        StopSessionLocked(sendStopToPeer: false, reason: state, errorMessage: err);
                        changed = true;
                    }
                    break;
                }
            }
        }
        if (changed) NotifyStatusChanged();
    }

    private void HandleClientRequest(string deviceId, JsonElement payload)
    {
        if (!_isDeviceAuthorized(deviceId)) return;

        var action = payload.TryGetProperty("action", out var actEl) ? actEl.GetString() : null;
        var mode = payload.TryGetProperty("mode", out var modeEl) ? modeEl.GetString() : null;

        if (string.Equals(action, "stop", StringComparison.Ordinal))
        {
            lock (_gate)
            {
                if (!string.Equals(_deviceId, deviceId, StringComparison.Ordinal) || _sessionId is null)
                {
                    SendPeerState(deviceId, "stopped", mode, null, null);
                    return;
                }
            }
            StopSession(sendStopToPeer: true, reason: "phone_requested_stop");
            return;
        }

        if (string.Equals(action, "start", StringComparison.Ordinal))
        {
            if (!AudioBridgeProtocolConstants.IsSupportedMode(mode))
            {
                SendPeerState(deviceId, "error", mode, null, "Unsupported audio mode.");
                return;
            }
            if (!StartSession(deviceId, mode!, out var err))
            {
                SendPeerState(deviceId, "error", mode, null, err ?? "Failed to start audio session.");
            }
        }
    }

    private void SendPeerState(string deviceId, string state, string? mode, string? sessionId, string? error)
    {
        try
        {
            _sendControlMessage(
                deviceId,
                AudioBridgeProtocolConstants.MsgState,
                new { sessionId = sessionId ?? "", mode, state, error },
                null);
        }
        catch { }
    }

    public async Task HandleWebSocketAsync(HttpContext context, CancellationToken stoppingToken)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var reqSessionId = context.Request.Headers[AudioBridgeProtocolConstants.SessionHeader].FirstOrDefault();
        var reqToken = context.Request.Headers[AudioBridgeProtocolConstants.TokenHeader].FirstOrDefault();

        string? activeMode;
        string? activeSessionId;
        string? activeDeviceId;
        CancellationTokenSource socketCts;

        lock (_gate)
        {
            if (_disposed ||
                _sessionId is null ||
                _token is null ||
                _deviceId is null ||
                string.IsNullOrEmpty(reqSessionId) ||
                string.IsNullOrEmpty(reqToken) ||
                !string.Equals(reqSessionId, _sessionId, StringComparison.Ordinal) ||
                !FixedTimeEqualsUtf8(reqToken, _token) ||
                !_isDeviceAuthorized(_deviceId))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            try { _activeSocketCts?.Cancel(); } catch { }
            _activeSocketCts?.Dispose();
            _activeSocketCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, context.RequestAborted);
            socketCts = _activeSocketCts;
            activeMode = _mode;
            activeSessionId = _sessionId;
            activeDeviceId = _deviceId;
            _socketConnected = true;
        }

        NotifyStatusChanged();
        _log?.Invoke($"[Audio] /ws/audio connected for {activeMode} ({activeSessionId[..8]})");

        using var ws = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        Channel<byte[]>? outboundChannel = null;
        WasapiAudioBridge.LoopbackCapturer? capturer = null;
        WasapiAudioBridge.PcmPlayer? player = null;

        try
        {
            if (activeMode == AudioBridgeProtocolConstants.ModePcToPhone)
            {
                outboundChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(16)
                {
                    SingleReader = true,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.DropOldest
                });

                capturer = new WasapiAudioBridge.LoopbackCapturer(pcmFrame =>
                {
                    if (socketCts.IsCancellationRequested) return;
                    var seq = Interlocked.Increment(ref _sendSequence);
                    var packet = new byte[AudioBridgeProtocolConstants.HeaderSize + pcmFrame.Length];
                    AudioBridgeCodec.WritePacket(
                        packet,
                        AudioBridgeProtocolConstants.DirectionPcToPhone,
                        seq,
                        pcmFrame.Span);
                    outboundChannel.Writer.TryWrite(packet);
                }, _log);

                lock (_gate) { _capturer = capturer; }
            }
            else if (activeMode is AudioBridgeProtocolConstants.ModePhoneToPc or AudioBridgeProtocolConstants.ModeMicToPc)
            {
                player = new WasapiAudioBridge.PcmPlayer(_log);
                lock (_gate) { _player = player; }
            }

            var sendTask = outboundChannel is not null
                ? RunSendLoopAsync(ws, outboundChannel, socketCts.Token)
                : Task.CompletedTask;

            var recvTask = RunReceiveLoopAsync(ws, activeMode, player, socketCts.Token);
            await Task.WhenAny(sendTask, recvTask).ConfigureAwait(false);
            try { socketCts.Cancel(); } catch { }
            await Task.WhenAll(
                sendTask.ContinueWith(_ => { }, TaskScheduler.Default),
                recvTask.ContinueWith(_ => { }, TaskScheduler.Default)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log?.Invoke($"[Audio] /ws/audio error: {ex.Message}");
        }
        finally
        {
            try
            {
                if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var closeCts = new CancellationTokenSource(500);
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Audio session ended", closeCts.Token).ConfigureAwait(false);
                }
            }
            catch { }

            var stoppedCurrent = false;
            lock (_gate)
            {
                if (ReferenceEquals(_capturer, capturer)) _capturer = null;
                if (ReferenceEquals(_player, player)) _player = null;

                if (string.Equals(_sessionId, activeSessionId, StringComparison.Ordinal))
                {
                    StopSessionLocked(sendStopToPeer: true, reason: "socket_closed", errorMessage: null);
                    stoppedCurrent = true;
                }
            }

            capturer?.Dispose();
            player?.Dispose();
            if (stoppedCurrent) NotifyStatusChanged();
        }
    }

    private static async Task RunSendLoopAsync(WebSocket ws, Channel<byte[]> channel, CancellationToken ct)
    {
        await foreach (var packet in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (ws.State != WebSocketState.Open) break;
            await ws.SendAsync(packet, WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
        }
    }

    private async Task RunReceiveLoopAsync(
        WebSocket ws,
        string? mode,
        WasapiAudioBridge.PcmPlayer? player,
        CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(AudioBridgeProtocolConstants.HeaderSize + AudioBridgeProtocolConstants.MaxPayloadBytes);
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var total = 0;
                ValueWebSocketReceiveResult result;
                do
                {
                    if (total >= buffer.Length)
                    {
                        _log?.Invoke("[Audio] Oversized WebSocket audio message dropped.");
                        return;
                    }
                    result = await ws.ReceiveAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    total += result.Count;
                } while (!result.EndOfMessage);

                var expectedDirection = mode == AudioBridgeProtocolConstants.ModeMicToPc
                    ? AudioBridgeProtocolConstants.DirectionMicToPc
                    : AudioBridgeProtocolConstants.DirectionPhoneToPc;
                if (result.MessageType == WebSocketMessageType.Binary &&
                    mode is AudioBridgeProtocolConstants.ModePhoneToPc or AudioBridgeProtocolConstants.ModeMicToPc &&
                    player is not null &&
                    AudioBridgeCodec.TryParsePacket(buffer.AsSpan(0, total), out var header, out var payload) &&
                    header.Direction == expectedDirection &&
                    header.SampleRate == AudioBridgeProtocolConstants.SampleRate &&
                    header.Channels == AudioBridgeProtocolConstants.Channels)
                {
                    player.Enqueue(payload);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void StopSessionLocked(bool sendStopToPeer, string? reason, string? errorMessage)
    {
        var oldSessionId = _sessionId;
        var oldDeviceId = _deviceId;

        _sessionId = null;
        _token = null;
        _deviceId = null;
        _mode = null;
        _socketConnected = false;
        if (errorMessage is not null) _lastError = errorMessage;

        try { _activeSocketCts?.Cancel(); } catch { }
        _activeSocketCts?.Dispose();
        _activeSocketCts = null;

        try { _capturer?.Dispose(); } catch { }
        _capturer = null;

        try { _player?.Dispose(); } catch { }
        _player = null;

        if (sendStopToPeer && oldDeviceId is not null && oldSessionId is not null)
        {
            try
            {
                _sendControlMessage(
                    oldDeviceId,
                    AudioBridgeProtocolConstants.MsgSessionStop,
                    new { sessionId = oldSessionId, reason = reason ?? "stopped" },
                    null);
            }
            catch { }
        }
    }

    private void NotifyStatusChanged()
    {
        StatusChanged?.Invoke(GetStatusSnapshot());
    }

    private static bool FixedTimeEqualsUtf8(string a, string b)
    {
        var bytesA = Encoding.UTF8.GetBytes(a);
        var bytesB = Encoding.UTF8.GetBytes(b);
        return CryptographicOperations.FixedTimeEquals(bytesA, bytesB);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopSessionLocked(sendStopToPeer: true, reason: "disposed", errorMessage: null);
        }
    }
}
