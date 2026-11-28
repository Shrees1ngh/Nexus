using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Nexus.Core.Protocol;
using Nexus.Core.Security;
using Nexus.Host.Pairing;
using Nexus.Host.Storage;

namespace Nexus.Host.Transport;

/// <summary>
/// Handles encrypted WebSocket (/ws) connections using Nexus.Core protocol models,
/// session-bound challenge-response authentication, QR pairing, and immediate revocation termination.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SecureWebSocketHandler
{
    public const int MaxConnections = 16;
    public const int MaxIncomingMessageBytes = 16 * 1024; // 16 KB
    public const int OutgoingQueueCapacity = 64;
    public static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan AuthChallengeTtl = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    private readonly string _hostDeviceId;
    private readonly string _hostName;
    private readonly string _tlsCertSha256;
    private readonly TrustedDeviceStore _deviceStore;
    private readonly PairingManager _pairingManager;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly ConcurrentDictionary<string, SessionClient> _activeSessions = new();
    private int _activeConnections;

    public SecureWebSocketHandler(
        string hostDeviceId,
        string hostName,
        string tlsCertSha256,
        TrustedDeviceStore deviceStore,
        PairingManager pairingManager,
        Func<DateTimeOffset>? utcNow = null)
    {
        _hostDeviceId = hostDeviceId;
        _hostName = hostName;
        _tlsCertSha256 = tlsCertSha256.Trim().ToUpperInvariant();
        _deviceStore = deviceStore;
        _pairingManager = pairingManager;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public int ActiveConnectionCount => Volatile.Read(ref _activeConnections);

    /// <summary>
    /// Immediately revokes a device in SQLite and terminates any active authenticated sessions for it.
    /// </summary>
    public bool RevokeDeviceAndDisconnect(string deviceId)
    {
        var revoked = _deviceStore.RevokeDevice(deviceId, _utcNow());
        foreach (var kvp in _activeSessions)
        {
            if (string.Equals(kvp.Value.AuthenticatedDeviceId, deviceId, StringComparison.Ordinal))
            {
                kvp.Value.State = ConnectionState.Revoked;
                kvp.Value.EnqueueError(null, ProtocolErrorCodes.Forbidden, "Device has been revoked.");
                kvp.Value.SessionCts.Cancel();
            }
        }
        return revoked;
    }

    public async Task HandleAsync(HttpContext context, CancellationToken appStoppingToken)
    {
        if (!context.Request.IsHttps)
        {
            context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
            await context.Response.WriteAsJsonAsync(new { error = "HTTPS/WSS required." }, appStoppingToken);
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "WebSocket upgrade required." }, appStoppingToken);
            return;
        }

        var count = Interlocked.Increment(ref _activeConnections);
        if (count > MaxConnections)
        {
            Interlocked.Decrement(ref _activeConnections);
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsJsonAsync(new { error = "WebSocket connection limit reached." }, appStoppingToken);
            return;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted,
            appStoppingToken);

        WebSocket? socket = null;
        SessionClient? client = null;

        try
        {
            socket = await context.WebSockets.AcceptWebSocketAsync();
            var sessionId = Guid.NewGuid().ToString("N");
            client = new SessionClient(sessionId, socket, linkedCts);
            _activeSessions[sessionId] = client;

            var ct = linkedCts.Token;
            var sendLoopTask = client.RunSendLoopAsync(ct);

            var negotiated = await NegotiateHelloAsync(client, ct);
            if (negotiated)
            {
                IssueAuthChallenge(client);
                await RunPostHelloLoopAsync(client, context.Connection.RemoteIpAddress, ct);
            }

            client.CompleteOutgoing();
            await sendLoopTask;
        }
        catch (OperationCanceledException)
        {
            // Expected on disconnect, timeout, revocation, or shutdown.
        }
        catch (WebSocketException)
        {
            // Expected on abrupt client disconnect.
        }
        finally
        {
            if (client is not null)
            {
                _activeSessions.TryRemove(client.SessionId, out _);
                _pairingManager.AbortForConnection(client.SessionId);
                client.CompleteOutgoing();
            }

            if (socket is not null)
            {
                if (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived)
                {
                    try
                    {
                        using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        var status = client?.State == ConnectionState.Revoked
                            ? WebSocketCloseStatus.PolicyViolation
                            : WebSocketCloseStatus.NormalClosure;
                        await socket.CloseAsync(status, "Closing", closeCts.Token);
                    }
                    catch
                    {
                        // Ignore close errors.
                    }
                }
                socket.Dispose();
            }

            Interlocked.Decrement(ref _activeConnections);
        }
    }

    private async Task<bool> NegotiateHelloAsync(SessionClient client, CancellationToken ct)
    {
        var receiveTask = ReceiveCompleteTextMessageAsync(client.Socket, ct);
        var timeoutTask = Task.Delay(HelloTimeout, ct);
        if (await Task.WhenAny(receiveTask, timeoutTask) == timeoutTask)
        {
            await CloseSafelyAsync(client.Socket, WebSocketCloseStatus.PolicyViolation, "Hello negotiation timeout.", ct);
            _ = receiveTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return false;
        }

        var outcome = await receiveTask;
        if (outcome.Status != ReceiveStatus.Text || outcome.Text is null)
        {
            await CloseForBadReceiveAsync(client.Socket, outcome, ct);
            return false;
        }

        ProtocolEnvelope? env;
        try
        {
            env = JsonSerializer.Deserialize<ProtocolEnvelope>(outcome.Text, ProtocolJson.Options);
        }
        catch (JsonException)
        {
            await SendErrorAndCloseAsync(client, null, ProtocolErrorCodes.InvalidEnvelope, "Malformed JSON.", WebSocketCloseStatus.InvalidPayloadData, ct);
            return false;
        }

        var envValidation = ProtocolValidator.ValidateEnvelope(env);
        if (!envValidation.IsValid)
        {
            await SendErrorAndCloseAsync(client, env?.Id, envValidation.ErrorCode!, envValidation.ErrorMessage!, WebSocketCloseStatus.InvalidPayloadData, ct);
            return false;
        }

        if (!string.Equals(env!.Type, MessageTypes.Hello, StringComparison.Ordinal))
        {
            await SendErrorAndCloseAsync(
                client,
                env.Id,
                ProtocolErrorCodes.Forbidden,
                $"Expected '{MessageTypes.Hello}' in state '{client.State}'.",
                WebSocketCloseStatus.PolicyViolation,
                ct);
            return false;
        }

        HelloPayload? hello;
        try
        {
            hello = env.Payload?.Deserialize<HelloPayload>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            await SendErrorAndCloseAsync(client, env.Id, ProtocolErrorCodes.InvalidEnvelope, "Invalid hello payload.", WebSocketCloseStatus.InvalidPayloadData, ct);
            return false;
        }

        var helloValidation = ProtocolValidator.ValidateHello(hello);
        if (!helloValidation.IsValid)
        {
            await SendErrorAndCloseAsync(client, env.Id, helloValidation.ErrorCode!, helloValidation.ErrorMessage!, WebSocketCloseStatus.InvalidPayloadData, ct);
            return false;
        }

        var negotiation = ProtocolNegotiator.Negotiate(
            new VersionRange(ProtocolNegotiator.CurrentProtocolVersion, ProtocolNegotiator.CurrentMinProtocolVersion),
            new VersionRange(hello!.ProtocolVersion, hello.MinProtocolVersion));

        if (!negotiation.IsCompatible)
        {
            await SendErrorAndCloseAsync(client, env.Id, negotiation.ErrorCode!, negotiation.ErrorMessage!, WebSocketCloseStatus.PolicyViolation, ct);
            return false;
        }

        client.ExpectedHelloDeviceId = hello.DeviceId;
        client.State = ConnectionState.Authenticating;

        var welcome = new WelcomePayload(
            SelectedVersion: negotiation.SelectedVersion!.Value,
            ProtocolVersion: ProtocolNegotiator.CurrentProtocolVersion,
            MinProtocolVersion: ProtocolNegotiator.CurrentMinProtocolVersion,
            DeviceId: _hostDeviceId,
            DeviceName: _hostName,
            DeviceKind: "windows",
            OsVersion: Environment.OSVersion.VersionString,
            Capabilities: ["heartbeat.v1", "pair.v1", "auth.v1", "chat.v1"]);

        client.EnqueueReply(MessageTypes.Welcome, env.Id, welcome);
        return true;
    }

    private void IssueAuthChallenge(SessionClient client)
    {
        var nonceBase64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var expiresAt = _utcNow().Add(AuthChallengeTtl);
        client.PendingChallenge = new PendingAuthChallenge(nonceBase64, expiresAt, client.ExpectedHelloDeviceId);

        var payload = new AuthChallengePayload(
            NonceBase64: nonceBase64,
            ServerDeviceId: _hostDeviceId,
            ExpiresAtUtc: expiresAt,
            SessionId: client.SessionId);

        client.EnqueueMessage(MessageTypes.AuthChallenge, payload);
    }

    private async Task RunPostHelloLoopAsync(
        SessionClient client,
        System.Net.IPAddress? remoteIp,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && client.Socket.State == WebSocketState.Open)
        {
            var receiveTask = ReceiveCompleteTextMessageAsync(client.Socket, ct);
            var idleTask = Task.Delay(IdleTimeout, ct);
            if (await Task.WhenAny(receiveTask, idleTask) == idleTask)
            {
                await CloseSafelyAsync(client.Socket, WebSocketCloseStatus.NormalClosure, "Idle timeout.", ct);
                _ = receiveTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                break;
            }

            var outcome = await receiveTask;
            if (outcome.Status != ReceiveStatus.Text || outcome.Text is null)
            {
                await CloseForBadReceiveAsync(client.Socket, outcome, ct);
                break;
            }

            ProtocolEnvelope? env;
            try
            {
                env = JsonSerializer.Deserialize<ProtocolEnvelope>(outcome.Text, ProtocolJson.Options);
            }
            catch (JsonException)
            {
                client.EnqueueError(null, ProtocolErrorCodes.InvalidEnvelope, "Malformed JSON.");
                continue;
            }

            var envValidation = ProtocolValidator.ValidateEnvelope(env);
            if (!envValidation.IsValid)
            {
                client.EnqueueError(env?.Id, envValidation.ErrorCode!, envValidation.ErrorMessage!);
                continue;
            }

            switch (env!.Type)
            {
                case MessageTypes.Ping:
                    client.EnqueueReply(MessageTypes.Pong, env.Id, env.Payload);
                    break;

                case MessageTypes.Hello:
                    client.EnqueueError(env.Id, ProtocolErrorCodes.Forbidden, $"Unexpected '{MessageTypes.Hello}' in state '{client.State}'.");
                    break;

                case MessageTypes.AuthResponse:
                    HandleAuthResponse(client, env);
                    break;

                case MessageTypes.PairRequest:
                    await HandlePairRequestAsync(client, remoteIp, env, ct);
                    break;

                case MessageTypes.PairCommit:
                    HandlePairCommit(client, env);
                    break;

                case MessageTypes.PairAbort:
                    _pairingManager.AbortForConnection(client.SessionId);
                    break;

                case MessageTypes.ChatMessage:
                    if (client.State != ConnectionState.PairedReady || client.AuthenticatedDeviceId is null)
                    {
                        client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Device authentication required.");
                        break;
                    }

                    var currentRecord = _deviceStore.GetDevice(client.AuthenticatedDeviceId);
                    if (currentRecord is null || currentRecord.RevokedAtUtc is not null)
                    {
                        client.State = ConnectionState.Revoked;
                        client.EnqueueError(env.Id, ProtocolErrorCodes.Forbidden, "Device has been revoked.");
                        client.SessionCts.Cancel();
                        break;
                    }

                    ChatMessagePayload? chat;
                    try
                    {
                        chat = env.Payload?.Deserialize<ChatMessagePayload>(ProtocolJson.Options);
                    }
                    catch (JsonException)
                    {
                        client.EnqueueError(env.Id, ProtocolErrorCodes.InvalidEnvelope, "Invalid chat.message payload.");
                        break;
                    }

                    if (chat is null || string.IsNullOrWhiteSpace(chat.Text))
                    {
                        client.EnqueueError(env.Id, ProtocolErrorCodes.InvalidEnvelope, "Chat text is required.");
                        break;
                    }

                    Console.WriteLine($"[Chat] {currentRecord.DeviceName} ({currentRecord.DeviceId}): {chat.Text}");
                    client.EnqueueReply(MessageTypes.ChatMessage, env.Id, new ChatMessagePayload(_hostName, $"Ack: {chat.Text}"));
                    break;

                default:
                    client.EnqueueError(env.Id, ProtocolErrorCodes.UnsupportedType, $"Unsupported message type '{env.Type}'.");
                    break;
            }
        }
    }

    private void HandleAuthResponse(SessionClient client, ProtocolEnvelope env)
    {
        if (client.State == ConnectionState.PairedReady)
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.Forbidden, "Session is already authenticated.");
            return;
        }

        var challenge = client.PendingChallenge;
        if (challenge is null || challenge.Consumed)
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "No active authentication challenge.");
            return;
        }

        // Single-use: consume immediately to prevent concurrent replay within the same session.
        challenge.Consumed = true;

        var now = _utcNow();
        if (now > challenge.ExpiresAtUtc)
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Authentication challenge expired.");
            return;
        }

        AuthResponsePayload? authResp;
        try
        {
            authResp = env.Payload?.Deserialize<AuthResponsePayload>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.InvalidEnvelope, "Invalid auth.response payload.");
            return;
        }

        if (authResp is null || string.IsNullOrWhiteSpace(authResp.DeviceId) || string.IsNullOrWhiteSpace(authResp.SignatureBase64))
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.InvalidEnvelope, "Missing deviceId or signatureBase64.");
            return;
        }

        if (challenge.ExpectedDeviceId is not null
            && !string.Equals(challenge.ExpectedDeviceId, authResp.DeviceId, StringComparison.Ordinal))
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "deviceId does not match hello deviceId.");
            return;
        }

        var device = _deviceStore.GetDevice(authResp.DeviceId);
        if (device is null)
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Device is not paired.");
            return;
        }

        if (device.RevokedAtUtc is not null)
        {
            client.State = ConnectionState.Revoked;
            client.EnqueueError(env.Id, ProtocolErrorCodes.Forbidden, "Device has been revoked.");
            return;
        }

        byte[] spkiBytes;
        try
        {
            spkiBytes = Convert.FromBase64String(device.PublicKeySpkiBase64);
        }
        catch
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.InternalError, "Stored public key is corrupted.");
            return;
        }

        var transcript = DeviceIdentity.BuildAuthResponseTranscript(
            client.SessionId,
            challenge.NonceBase64,
            _hostDeviceId,
            authResp.DeviceId,
            _tlsCertSha256,
            challenge.ExpiresAtUtc.ToString("O"),
            authResp.TimestampUtc.ToString("O"));

        if (!DeviceIdentity.VerifyDerBase64(spkiBytes, transcript, authResp.SignatureBase64))
        {
            var transcriptDigest = Convert.ToHexString(SHA256.HashData(transcript))[..12];
            var keyDigest = Convert.ToHexString(SHA256.HashData(spkiBytes))[..12];
            Console.WriteLine(
                $"[Auth] Signature verification failed for {authResp.DeviceId} (session={client.SessionId[..8]}, transcriptBytes={transcript.Length}, transcriptSha={transcriptDigest}, keySha={keyDigest}).");
            client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Invalid ECDSA signature in auth.response.");
            return;
        }

        _deviceStore.UpdateLastSeen(device.DeviceId, now);
        client.AuthenticatedDeviceId = device.DeviceId;
        client.State = ConnectionState.PairedReady;

        client.EnqueueReply(MessageTypes.AuthOk, env.Id, new AuthOkPayload(device.DeviceId, _hostDeviceId));
    }

    private async Task HandlePairRequestAsync(
        SessionClient client,
        System.Net.IPAddress? remoteIp,
        ProtocolEnvelope env,
        CancellationToken ct)
    {
        if (client.State == ConnectionState.PairedReady)
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.Forbidden, "Session is already authenticated.");
            return;
        }

        PairRequestPayload? req;
        try
        {
            req = env.Payload?.Deserialize<PairRequestPayload>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.InvalidEnvelope, "Invalid pair.request payload.");
            return;
        }

        var outcome = await _pairingManager.HandlePairRequestAsync(client.SessionId, remoteIp, req, ct);
        if (!outcome.Accepted || outcome.Challenge is null)
        {
            client.EnqueueError(env.Id, outcome.ErrorCode ?? ProtocolErrorCodes.PairingRejected, outcome.ErrorMessage ?? "Pairing rejected.");
            return;
        }

        client.EnqueueReply(MessageTypes.PairChallenge, env.Id, outcome.Challenge);
    }

    private void HandlePairCommit(SessionClient client, ProtocolEnvelope env)
    {
        PairCommitPayload? commit;
        try
        {
            commit = env.Payload?.Deserialize<PairCommitPayload>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            client.EnqueueError(env.Id, ProtocolErrorCodes.InvalidEnvelope, "Invalid pair.commit payload.");
            return;
        }

        var outcome = _pairingManager.HandlePairCommit(client.SessionId, commit);
        if (!outcome.Accepted || outcome.Ack is null)
        {
            client.EnqueueError(env.Id, outcome.ErrorCode ?? ProtocolErrorCodes.PairingRejected, outcome.ErrorMessage ?? "Pairing commit rejected.");
            return;
        }

        client.AuthenticatedDeviceId = commit!.DeviceId;
        client.State = ConnectionState.PairedReady;
        client.EnqueueReply(MessageTypes.PairAck, env.Id, outcome.Ack);
    }

    private static async Task SendErrorAndCloseAsync(
        SessionClient client,
        string? replyTo,
        string code,
        string message,
        WebSocketCloseStatus closeStatus,
        CancellationToken ct)
    {
        client.State = ConnectionState.Failed;
        client.EnqueueError(replyTo, code, message);
        await Task.Delay(50, ct);
        await CloseSafelyAsync(client.Socket, closeStatus, message, ct);
    }

    private static async Task<ReceiveOutcome> ReceiveCompleteTextMessageAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[2048];
        using var ms = new MemoryStream();

        while (true)
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return new ReceiveOutcome(ReceiveStatus.Closed, null);
            }

            if (result.MessageType == WebSocketMessageType.Binary)
            {
                return new ReceiveOutcome(ReceiveStatus.BinaryNotSupported, null);
            }

            if (ms.Length + result.Count > MaxIncomingMessageBytes)
            {
                return new ReceiveOutcome(ReceiveStatus.TooLarge, null);
            }

            if (result.Count > 0)
            {
                ms.Write(buffer, 0, result.Count);
            }

            if (result.EndOfMessage)
            {
                return new ReceiveOutcome(ReceiveStatus.Text, Encoding.UTF8.GetString(ms.ToArray()));
            }
        }
    }

    private static async Task CloseForBadReceiveAsync(WebSocket socket, ReceiveOutcome outcome, CancellationToken ct)
    {
        switch (outcome.Status)
        {
            case ReceiveStatus.BinaryNotSupported:
                await CloseSafelyAsync(socket, WebSocketCloseStatus.InvalidMessageType, "Binary messages are not supported.", ct);
                break;
            case ReceiveStatus.TooLarge:
                await CloseSafelyAsync(socket, WebSocketCloseStatus.MessageTooBig, "Message exceeds 16 KB limit.", ct);
                break;
            case ReceiveStatus.Closed:
                await CloseSafelyAsync(socket, WebSocketCloseStatus.NormalClosure, "Closed by client.", ct);
                break;
        }
    }

    private static async Task CloseSafelyAsync(
        WebSocket socket,
        WebSocketCloseStatus status,
        string description,
        CancellationToken ct)
    {
        if (socket.State != WebSocketState.Open && socket.State != WebSocketState.CloseReceived)
        {
            return;
        }

        try
        {
            using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            closeCts.CancelAfter(TimeSpan.FromSeconds(2));
            await socket.CloseAsync(status, description, closeCts.Token);
        }
        catch
        {
            // Ignore close errors.
        }
    }

    private enum ReceiveStatus
    {
        Text,
        Closed,
        BinaryNotSupported,
        TooLarge
    }

    private sealed record ReceiveOutcome(ReceiveStatus Status, string? Text);

    private sealed class PendingAuthChallenge
    {
        public PendingAuthChallenge(string nonceBase64, DateTimeOffset expiresAtUtc, string? expectedDeviceId)
        {
            NonceBase64 = nonceBase64;
            ExpiresAtUtc = expiresAtUtc;
            ExpectedDeviceId = expectedDeviceId;
        }

        public string NonceBase64 { get; }
        public DateTimeOffset ExpiresAtUtc { get; }
        public string? ExpectedDeviceId { get; }
        public bool Consumed { get; set; }
    }

    private sealed class SessionClient
    {
        private readonly Channel<string> _outgoing = Channel.CreateBounded<string>(
            new BoundedChannelOptions(OutgoingQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false
            });

        public SessionClient(string sessionId, WebSocket socket, CancellationTokenSource sessionCts)
        {
            SessionId = sessionId;
            Socket = socket;
            SessionCts = sessionCts;
        }

        public string SessionId { get; }
        public WebSocket Socket { get; }
        public CancellationTokenSource SessionCts { get; }
        public ConnectionState State { get; set; } = ConnectionState.Connecting;
        public string? ExpectedHelloDeviceId { get; set; }
        public string? AuthenticatedDeviceId { get; set; }
        public PendingAuthChallenge? PendingChallenge { get; set; }

        public bool TryEnqueue(string json) => _outgoing.Writer.TryWrite(json);

        public void EnqueueMessage<T>(string type, T payload)
        {
            var env = new ProtocolEnvelope(
                V: 1,
                Type: type,
                Id: Guid.NewGuid().ToString("N"),
                TimestampUtc: DateTimeOffset.UtcNow,
                Payload: JsonSerializer.SerializeToElement(payload, ProtocolJson.Options));
            TryEnqueue(JsonSerializer.Serialize(env, ProtocolJson.Options));
        }

        public void EnqueueReply<T>(string type, string replyTo, T payload)
        {
            var env = new ProtocolEnvelope(
                V: 1,
                Type: type,
                Id: Guid.NewGuid().ToString("N"),
                TimestampUtc: DateTimeOffset.UtcNow,
                Payload: payload is JsonElement je ? je : JsonSerializer.SerializeToElement(payload, ProtocolJson.Options),
                ReplyTo: replyTo);
            TryEnqueue(JsonSerializer.Serialize(env, ProtocolJson.Options));
        }

        public void EnqueueError(string? replyTo, string code, string message)
        {
            var errEnv = new ProtocolEnvelope(
                V: 1,
                Type: MessageTypes.Error,
                Id: Guid.NewGuid().ToString("N"),
                TimestampUtc: DateTimeOffset.UtcNow,
                Payload: JsonSerializer.SerializeToElement(new ErrorPayload(code, message, Retryable: false), ProtocolJson.Options),
                ReplyTo: replyTo);
            TryEnqueue(JsonSerializer.Serialize(errEnv, ProtocolJson.Options));
        }

        public void CompleteOutgoing() => _outgoing.Writer.TryComplete();

        public async Task RunSendLoopAsync(CancellationToken ct)
        {
            try
            {
                await foreach (var json in _outgoing.Reader.ReadAllAsync(ct))
                {
                    if (Socket.State != WebSocketState.Open)
                    {
                        break;
                    }

                    var bytes = Encoding.UTF8.GetBytes(json);
                    await Socket.SendAsync(
                        new ArraySegment<byte>(bytes),
                        WebSocketMessageType.Text,
                        endOfMessage: true,
                        ct);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }
            catch (WebSocketException)
            {
                // Expected on abrupt disconnect.
            }
        }
    }
}
