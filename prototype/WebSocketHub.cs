using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

[assembly: InternalsVisibleTo("Nexus.OverflowTest")]

namespace Nexus.Prototype;

/// <summary>
/// Manages authenticated WebSocket connections, per-client bounded send queues,
/// origin validation, frame size limits, and safe broadcasting.
/// </summary>
public sealed class WebSocketHub
{
    public const int MaxConnections = 16;
    public const int MaxIncomingMessageBytes = 4 * 1024; // 4 KB
    public const int OutgoingQueueCapacity = 64;
    public static readonly TimeSpan AuthTimeout = TimeSpan.FromSeconds(5);

    // Match ASP.NET Core Minimal API camelCase JSON serialization contract.
    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentDictionary<Guid, WebSocketClient> _clients = new();
    private int _activeConnections;

    public int ActiveConnectionCount => Volatile.Read(ref _activeConnections);

    public async Task HandleConnectionAsync(
        HttpContext context,
        byte[] expectedTokenBytes,
        string serverInstanceId,
        CancellationToken appStoppingToken)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "WebSocket upgrade required." }, appStoppingToken);
            return;
        }

        if (!IsValidOrigin(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "Invalid or missing Origin header." }, appStoppingToken);
            return;
        }

        // Enforce connection limit atomically before accepting the socket (includes unauthenticated connections).
        var currentCount = Interlocked.Increment(ref _activeConnections);
        if (currentCount > MaxConnections)
        {
            Interlocked.Decrement(ref _activeConnections);
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsJsonAsync(new { error = "WebSocket connection limit reached." }, appStoppingToken);
            return;
        }

        var clientId = Guid.NewGuid();
        WebSocket? socket = null;
        WebSocketClient? client = null;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted,
            appStoppingToken);
        var ct = linkedCts.Token;

        try
        {
            socket = await context.WebSockets.AcceptWebSocketAsync();
            client = new WebSocketClient(clientId, socket);
            _clients.TryAdd(clientId, client);

            // Start the dedicated single-writer send loop for this connection.
            var sendLoopTask = client.RunSendLoopAsync(ct);

            // Require valid authentication within AuthTimeout before any protected data is sent.
            var authenticated = await AuthenticateClientAsync(client, expectedTokenBytes, serverInstanceId, ct);
            if (authenticated)
            {
                await ReceiveLoopAsync(client, ct);
            }

            client.CompleteOutgoing();
            await sendLoopTask;
        }
        catch (OperationCanceledException)
        {
            // Expected on client disconnect, auth timeout, or server shutdown.
        }
        catch (WebSocketException)
        {
            // Expected when a client disconnects abruptly.
        }
        finally
        {
            if (client is not null)
            {
                _clients.TryRemove(clientId, out _);
                client.CompleteOutgoing();
            }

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
                        // Ignore errors while closing an already-broken socket.
                    }
                }
                socket.Dispose();
            }

            Interlocked.Decrement(ref _activeConnections);
        }
    }

    /// <summary>
    /// Enqueues a new chat message to all authenticated clients without blocking on slow receivers.
    /// If a client's bounded queue is full, it is disconnected so it can reconnect and resync cleanly.
    /// </summary>
    public void BroadcastMessage(object messagePayload)
    {
        var json = JsonSerializer.Serialize(new
        {
            type = "message",
            message = messagePayload
        }, WebJsonOptions);

        foreach (var pair in _clients)
        {
            var client = pair.Value;
            if (!client.IsAuthenticated)
            {
                continue;
            }

            if (!client.TryEnqueue(json))
            {
                // Queue full: complete outgoing channel and abort slow socket so it reconnects & recovers via ?afterId=.
                client.MarkOverflowAndClose();
            }
        }
    }

    public static bool IsValidOrigin(HttpRequest request)
    {
        if (!request.Headers.TryGetValue("Origin", out var originValues))
        {
            return false;
        }

        var originRaw = originValues.ToString().Trim();
        if (!Uri.TryCreate(originRaw, UriKind.Absolute, out var originUri))
        {
            return false;
        }

        var expectedScheme = request.Scheme;
        var expectedHost = request.Host.Host;
        var expectedPort = request.Host.Port
            ?? (expectedScheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? 443 : 80);

        return string.Equals(originUri.Scheme, expectedScheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(originUri.Host, expectedHost, StringComparison.OrdinalIgnoreCase)
            && originUri.Port == expectedPort;
    }

    private static async Task<bool> AuthenticateClientAsync(
        WebSocketClient client,
        byte[] expectedTokenBytes,
        string serverInstanceId,
        CancellationToken ct)
    {
        var receiveTask = ReceiveCompleteTextMessageAsync(client.Socket, ct);
        var timeoutTask = Task.Delay(AuthTimeout, ct);
        var completed = await Task.WhenAny(receiveTask, timeoutTask);

        if (completed == timeoutTask)
        {
            await CloseSafelyAsync(client.Socket, (WebSocketCloseStatus)4001, "Authentication timeout.", ct);
            // Observe any exception from the pending receive after closing the socket.
            _ = receiveTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return false;
        }

        var outcome = await receiveTask;

        if (outcome.Status != ReceiveStatus.Text || outcome.Text is null)
        {
            await CloseForBadReceiveAsync(client.Socket, outcome, ct);
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(outcome.Text);
            var root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out var typeProp)
                || typeProp.ValueKind != JsonValueKind.String
                || !string.Equals(typeProp.GetString(), "auth", StringComparison.Ordinal))
            {
                await CloseSafelyAsync(client.Socket, (WebSocketCloseStatus)4001, "Authentication required.", ct);
                return false;
            }

            if (!root.TryGetProperty("token", out var tokenProp)
                || tokenProp.ValueKind != JsonValueKind.String)
            {
                await CloseSafelyAsync(client.Socket, (WebSocketCloseStatus)4001, "Invalid access token.", ct);
                return false;
            }

            var provided = (tokenProp.GetString() ?? string.Empty).Trim();
            var providedBytes = Encoding.UTF8.GetBytes(provided);
            var valid = providedBytes.Length == expectedTokenBytes.Length
                && CryptographicOperations.FixedTimeEquals(providedBytes, expectedTokenBytes);

            if (!valid)
            {
                await CloseSafelyAsync(client.Socket, (WebSocketCloseStatus)4001, "Invalid access token.", ct);
                return false;
            }

            client.MarkAuthenticated();
            client.TryEnqueue(JsonSerializer.Serialize(new
            {
                type = "auth_ok",
                serverInstanceId
            }, WebJsonOptions));
            return true;
        }
        catch (JsonException)
        {
            await CloseSafelyAsync(client.Socket, WebSocketCloseStatus.InvalidPayloadData, "Invalid JSON.", ct);
            return false;
        }
    }

    private static async Task ReceiveLoopAsync(WebSocketClient client, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && client.Socket.State == WebSocketState.Open)
        {
            var outcome = await ReceiveCompleteTextMessageAsync(client.Socket, ct);
            if (outcome.Status != ReceiveStatus.Text || outcome.Text is null)
            {
                await CloseForBadReceiveAsync(client.Socket, outcome, ct);
                break;
            }

            try
            {
                using var doc = JsonDocument.Parse(outcome.Text);
                var root = doc.RootElement;

                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("type", out var typeProp)
                    || typeProp.ValueKind != JsonValueKind.String)
                {
                    client.TryEnqueue(JsonSerializer.Serialize(new
                    {
                        type = "error",
                        error = "Unsupported message format."
                    }, WebJsonOptions));
                    continue;
                }

                var msgType = typeProp.GetString();
                if (string.Equals(msgType, "ping", StringComparison.Ordinal))
                {
                    string? pingId = null;
                    if (root.TryGetProperty("id", out var idProp))
                    {
                        pingId = idProp.ValueKind switch
                        {
                            JsonValueKind.String => idProp.GetString(),
                            JsonValueKind.Number => idProp.GetRawText(),
                            _ => null
                        };
                    }

                    client.TryEnqueue(JsonSerializer.Serialize(new
                    {
                        type = "pong",
                        id = pingId
                    }, WebJsonOptions));
                }
                else
                {
                    client.TryEnqueue(JsonSerializer.Serialize(new
                    {
                        type = "error",
                        error = "Unsupported message type."
                    }, WebJsonOptions));
                }
            }
            catch (JsonException)
            {
                client.TryEnqueue(JsonSerializer.Serialize(new
                {
                    type = "error",
                    error = "Malformed JSON."
                }, WebJsonOptions));
            }
        }
    }

    private static async Task<ReceiveOutcome> ReceiveCompleteTextMessageAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[1024];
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
                await CloseSafelyAsync(socket, WebSocketCloseStatus.MessageTooBig, "Message exceeds 4 KB limit.", ct);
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
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));
            await socket.CloseAsync(status, description, timeoutCts.Token);
        }
        catch
        {
            // Ignore errors on closing sockets.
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

    internal sealed class WebSocketClient
    {
        private readonly Channel<string> _outgoing = Channel.CreateBounded<string>(
            new BoundedChannelOptions(OutgoingQueueCapacity)
            {
                // BoundedChannelFullMode.Wait makes TryWrite non-blocking AND return false when full.
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false
            });

        private int _authenticated;

        public WebSocketClient(Guid id, WebSocket socket)
        {
            Id = id;
            Socket = socket;
        }

        public Guid Id { get; }
        public WebSocket Socket { get; }
        public bool IsAuthenticated => Volatile.Read(ref _authenticated) == 1;

        public void MarkAuthenticated() => Volatile.Write(ref _authenticated, 1);

        public bool TryEnqueue(string json) => _outgoing.Writer.TryWrite(json);

        public void CompleteOutgoing() => _outgoing.Writer.TryComplete();

        public void MarkOverflowAndClose()
        {
            _outgoing.Writer.TryComplete();
            try
            {
                Socket.Abort();
            }
            catch
            {
                // Ignore abort errors on already-closing sockets.
            }
        }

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
                // Expected on shutdown or disconnect.
            }
            catch (WebSocketException)
            {
                // Expected if the client disconnects mid-send.
            }
        }
    }
}
