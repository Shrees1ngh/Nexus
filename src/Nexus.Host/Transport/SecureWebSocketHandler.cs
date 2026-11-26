using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Nexus.Core.Protocol;

namespace Nexus.Host.Transport;

/// <summary>
/// Handles encrypted WebSocket (/ws) connections using Nexus.Core protocol models,
/// version negotiation, state validation, and bounded single-writer send queues.
/// </summary>
public sealed class SecureWebSocketHandler
{
    public const int MaxConnections = 16;
    public const int MaxIncomingMessageBytes = 16 * 1024; // 16 KB
    public const int OutgoingQueueCapacity = 64;
    public static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    private readonly string _hostDeviceId;
    private readonly string _hostName;
    private int _activeConnections;

    public SecureWebSocketHandler(string hostDeviceId, string hostName)
    {
        _hostDeviceId = hostDeviceId;
        _hostName = hostName;
    }

    public int ActiveConnectionCount => Volatile.Read(ref _activeConnections);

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
        var ct = linkedCts.Token;

        WebSocket? socket = null;
        SessionClient? client = null;

        try
        {
            socket = await context.WebSockets.AcceptWebSocketAsync();
            client = new SessionClient(socket);
            var sendLoopTask = client.RunSendLoopAsync(ct);

            var negotiated = await NegotiateHelloAsync(client, ct);
            if (negotiated)
            {
                await RunPostHelloLoopAsync(client, ct);
            }

            client.CompleteOutgoing();
            await sendLoopTask;
        }
        catch (OperationCanceledException)
        {
            // Expected on disconnect, timeout, or shutdown.
        }
        catch (WebSocketException)
        {
            // Expected on abrupt client disconnect.
        }
        finally
        {
            client?.CompleteOutgoing();

            if (socket is not null)
            {
                if (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived)
                {
                    try
                    {
                        using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", closeCts.Token);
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
            // Reject non-hello messages before handshake completes (invalid state transition).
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

        // Capabilities are compatibility metadata only; Subphase 3B stops at Authenticating
        // until Subphase 3C introduces cryptographic device authentication.
        client.State = ConnectionState.Authenticating;

        var welcome = new WelcomePayload(
            SelectedVersion: negotiation.SelectedVersion!.Value,
            ProtocolVersion: ProtocolNegotiator.CurrentProtocolVersion,
            MinProtocolVersion: ProtocolNegotiator.CurrentMinProtocolVersion,
            DeviceId: _hostDeviceId,
            DeviceName: _hostName,
            DeviceKind: "windows",
            OsVersion: Environment.OSVersion.VersionString,
            Capabilities: ["heartbeat.v1"]);

        var reply = new ProtocolEnvelope(
            V: 1,
            Type: MessageTypes.Welcome,
            Id: Guid.NewGuid().ToString("N"),
            TimestampUtc: DateTimeOffset.UtcNow,
            Payload: JsonSerializer.SerializeToElement(welcome, ProtocolJson.Options),
            ReplyTo: env.Id);

        client.TryEnqueue(JsonSerializer.Serialize(reply, ProtocolJson.Options));
        return true;
    }

    private static async Task RunPostHelloLoopAsync(SessionClient client, CancellationToken ct)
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

            if (string.Equals(env!.Type, MessageTypes.Ping, StringComparison.Ordinal))
            {
                var pong = new ProtocolEnvelope(
                    V: 1,
                    Type: MessageTypes.Pong,
                    Id: Guid.NewGuid().ToString("N"),
                    TimestampUtc: DateTimeOffset.UtcNow,
                    Payload: env.Payload,
                    ReplyTo: env.Id);
                client.TryEnqueue(JsonSerializer.Serialize(pong, ProtocolJson.Options));
            }
            else if (string.Equals(env.Type, MessageTypes.Hello, StringComparison.Ordinal))
            {
                // Duplicate hello after negotiation is an invalid state transition.
                client.EnqueueError(env.Id, ProtocolErrorCodes.Forbidden, $"Unexpected '{MessageTypes.Hello}' in state '{client.State}'.");
            }
            else if (string.Equals(env.Type, MessageTypes.ChatMessage, StringComparison.Ordinal))
            {
                // Protected functionality is blocked until Subphase 3C authentication is implemented.
                client.EnqueueError(env.Id, ProtocolErrorCodes.Unauthorized, "Device authentication required (Subphase 3C).");
            }
            else
            {
                client.EnqueueError(env.Id, ProtocolErrorCodes.UnsupportedType, $"Unsupported message type '{env.Type}'.");
            }
        }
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

    private sealed class SessionClient
    {
        private readonly Channel<string> _outgoing = Channel.CreateBounded<string>(
            new BoundedChannelOptions(OutgoingQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false
            });

        public SessionClient(WebSocket socket)
        {
            Socket = socket;
        }

        public WebSocket Socket { get; }
        public ConnectionState State { get; set; } = ConnectionState.Connecting;

        public bool TryEnqueue(string json) => _outgoing.Writer.TryWrite(json);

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
