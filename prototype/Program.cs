using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nexus.Prototype;

const int MaxMessages = 100;
const int MaxSenderLength = 50;
const int MaxTextLength = 2000;
const int MaxRequestBodyBytes = 16 * 1024; // 16 KB: ample for 2,050 UTF-8 chars + JSON overhead
const string TokenHeaderName = "X-Nexus-Token";
const string DefaultLocalUrl = "http://localhost:5000";

var builder = WebApplication.CreateBuilder(args);

// Enforce a small request body limit appropriate for Phase 1 JSON message payloads.
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = MaxRequestBodyBytes;
});

// Bind to localhost by default so the prototype is not exposed to the LAN unintentionally.
// For trusted LAN testing, pass: --urls "http://<your-wifi-ipv4>:5000"
var hasUrlsArg = args.Any(a => a.StartsWith("--urls", StringComparison.OrdinalIgnoreCase));
var hasUrlsEnv = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS"));
if (!hasUrlsArg && !hasUrlsEnv)
{
    builder.WebHost.UseUrls(DefaultLocalUrl);
}

var app = builder.Build();

// Generate a fresh, random temporary access token on each startup (never hardcoded or persisted).
var accessToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
var expectedTokenBytes = Encoding.UTF8.GetBytes(accessToken);
var serverInstanceId = Guid.NewGuid().ToString("N");
var serverStartedUtc = DateTimeOffset.UtcNow;

// Thread-safe in-memory message store (cleared when the server stops).
var storeLock = new object();
var messages = new List<ChatMessage>();
long nextMessageId = 1;

var wsHub = new WebSocketHub();

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(30)
});

// Serve static files from wwwroot/ (index.html at "/").
// Note: No permissive CORS policy is configured; the browser UI is served same-origin.
app.UseDefaultFiles();
app.UseStaticFiles();

// Unauthenticated reachability check: returns minimal info only.
app.MapGet("/api/status", () => Results.Ok(new
{
    status = "running",
    service = "Nexus Prototype"
}));

// Authenticated detailed server status.
app.MapGet("/api/status/details", (HttpRequest request) =>
{
    if (!IsAuthorized(request, expectedTokenBytes))
    {
        return Results.Unauthorized();
    }

    int messageCount;
    lock (storeLock)
    {
        messageCount = messages.Count;
    }

    var uptime = DateTimeOffset.UtcNow - serverStartedUtc;

    return Results.Ok(new
    {
        status = "running",
        serverInstanceId,
        startedAtUtc = serverStartedUtc,
        uptimeSeconds = (long)uptime.TotalSeconds,
        messageCount,
        maxMessages = MaxMessages,
        webSocketConnections = wsHub.ActiveConnectionCount
    });
});

// Authenticated message retrieval (supports optional ?afterId=<id> for missed-message recovery).
app.MapGet("/api/messages", (HttpRequest request, long? afterId) =>
{
    if (!IsAuthorized(request, expectedTokenBytes))
    {
        return Results.Unauthorized();
    }

    List<ChatMessage> snapshot;
    long? oldestAvailableId;
    long latestId;
    bool historyTruncated;

    lock (storeLock)
    {
        oldestAvailableId = messages.Count > 0 ? messages[0].Id : null;
        latestId = messages.Count > 0 ? messages[^1].Id : 0;

        if (afterId.HasValue && afterId.Value > 0)
        {
            historyTruncated = oldestAvailableId.HasValue && oldestAvailableId.Value > afterId.Value + 1;
            snapshot = messages.Where(m => m.Id > afterId.Value).ToList();
        }
        else
        {
            historyTruncated = false;
            snapshot = [.. messages];
        }
    }

    return Results.Ok(new
    {
        serverInstanceId,
        messages = snapshot,
        historyTruncated,
        oldestAvailableId,
        latestId
    });
});

// Authenticated message submission with strict input validation.
app.MapPost("/api/messages", async (HttpRequest request) =>
{
    if (!IsAuthorized(request, expectedTokenBytes))
    {
        return Results.Unauthorized();
    }

    MessageInput? input;
    try
    {
        input = await request.ReadFromJsonAsync<MessageInput>();
    }
    catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
    {
        return Results.Json(
            new { error = $"Request body exceeds the {MaxRequestBodyBytes} byte limit." },
            statusCode: StatusCodes.Status413PayloadTooLarge);
    }
    catch (JsonException)
    {
        return Results.BadRequest(new { error = "Invalid JSON payload." });
    }

    if (input is null)
    {
        return Results.BadRequest(new { error = "Request body is required." });
    }

    var sender = (input.Sender ?? string.Empty).Trim();
    var text = (input.Text ?? string.Empty).Trim();

    if (sender.Length == 0)
    {
        return Results.BadRequest(new { error = "Sender name is required." });
    }

    if (sender.Length > MaxSenderLength)
    {
        return Results.BadRequest(new { error = $"Sender name must be {MaxSenderLength} characters or fewer." });
    }

    if (text.Length == 0)
    {
        return Results.BadRequest(new { error = "Message text cannot be empty." });
    }

    if (text.Length > MaxTextLength)
    {
        return Results.BadRequest(new { error = $"Message text must be {MaxTextLength} characters or fewer." });
    }

    ChatMessage created;
    lock (storeLock)
    {
        if (messages.Count >= MaxMessages)
        {
            messages.RemoveAt(0);
        }

        created = new ChatMessage(
            Id: nextMessageId++,
            Sender: sender,
            Text: text,
            TimestampUtc: DateTimeOffset.UtcNow);

        messages.Add(created);

        // Enqueue inside storeLock so WebSocket clients receive broadcasts in strict ID order.
        // TryEnqueue is non-blocking, so holding storeLock does not wait on network I/O.
        wsHub.BroadcastMessage(created);
    }

    return Results.Created($"/api/messages/{created.Id}", created);
});

// Authenticated WebSocket endpoint (token sent in first JSON frame, never in the URL).
app.Map("/ws", (HttpContext context) =>
    wsHub.HandleConnectionAsync(context, expectedTokenBytes, serverInstanceId, app.Lifetime.ApplicationStopping));

app.Lifetime.ApplicationStarted.Register(() =>
{
    Console.WriteLine();
    Console.WriteLine("============================================================");
    Console.WriteLine("  Project Nexus — Phase 1 Communication Prototype");
    Console.WriteLine("============================================================");
    Console.WriteLine($"  Listening on : {string.Join(", ", app.Urls)}");
    Console.WriteLine($"  Access Token : {accessToken}");
    Console.WriteLine("------------------------------------------------------------");
    Console.WriteLine("  SECURITY NOTICE:");
    Console.WriteLine("  - Experimental HTTP only. Do not send sensitive data.");
    Console.WriteLine("  - Do not expose this server to the public internet.");
    Console.WriteLine("  - Press Ctrl+C to stop (clears all in-memory messages).");
    Console.WriteLine("============================================================");
    Console.WriteLine();
});

app.Run();

static bool IsAuthorized(HttpRequest request, byte[] expectedTokenBytes)
{
    if (!request.Headers.TryGetValue(TokenHeaderName, out var providedValues))
    {
        return false;
    }

    var provided = providedValues.ToString().Trim();
    if (string.IsNullOrEmpty(provided))
    {
        return false;
    }

    var providedBytes = Encoding.UTF8.GetBytes(provided);
    return providedBytes.Length == expectedTokenBytes.Length
        && CryptographicOperations.FixedTimeEquals(providedBytes, expectedTokenBytes);
}

sealed record MessageInput(string? Sender, string? Text);

sealed record ChatMessage(long Id, string Sender, string Text, DateTimeOffset TimestampUtc);
