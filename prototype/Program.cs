using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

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
var serverStartedUtc = DateTimeOffset.UtcNow;

// Thread-safe in-memory message store (cleared when the server stops).
var storeLock = new object();
var messages = new List<ChatMessage>();
long nextMessageId = 1;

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
        startedAtUtc = serverStartedUtc,
        uptimeSeconds = (long)uptime.TotalSeconds,
        messageCount,
        maxMessages = MaxMessages
    });
});

// Authenticated message retrieval.
app.MapGet("/api/messages", (HttpRequest request) =>
{
    if (!IsAuthorized(request, expectedTokenBytes))
    {
        return Results.Unauthorized();
    }

    List<ChatMessage> snapshot;
    lock (storeLock)
    {
        snapshot = [.. messages];
    }

    return Results.Ok(new { messages = snapshot });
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
    }

    return Results.Created($"/api/messages/{created.Id}", created);
});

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
