using System.Security.Authentication;
using Nexus.Host.Security;
using Nexus.Host.Transport;

const string DefaultHttpsUrl = "https://127.0.0.1:5443";

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("Nexus.Host Subphase 3B requires Windows for DPAPI certificate protection.");
    return 1;
}

// Parse optional --data-dir <path> without interfering with ASP.NET Core args.
var dataDir = CertificateManager.GetDefaultDataDir();
var aspNetArgs = new List<string>();
for (var i = 0; i < args.Length; i++)
{
    if (string.Equals(args[i], "--data-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
    {
        dataDir = args[++i];
    }
    else
    {
        aspNetArgs.Add(args[i]);
    }
}

// Determine configured URLs and enforce HTTPS/WSS exclusively (fail closed on any http:// URL).
var configuredUrls = ResolveConfiguredUrls(aspNetArgs, DefaultHttpsUrl);
foreach (var url in configuredUrls)
{
    if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
        || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
    {
        Console.Error.WriteLine($"FATAL: Plaintext HTTP/WS is forbidden in Nexus.Host. Invalid URL: '{url}'");
        return 1;
    }
}

using var hostCert = CertificateManager.LoadOrCreateCertificate(dataDir);
var fingerprint = CertificateManager.ComputeSha256Fingerprint(hostCert);
var hostDeviceId = $"host-{fingerprint[..16].ToLowerInvariant()}";

var builder = WebApplication.CreateBuilder([.. aspNetArgs]);
builder.WebHost.UseUrls(configuredUrls);
builder.WebHost.ConfigureKestrel(options =>
{
    options.ConfigureHttpsDefaults(https =>
    {
        https.ServerCertificate = hostCert;
        https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
    });
});

var app = builder.Build();
var wsHandler = new SecureWebSocketHandler(hostDeviceId, Environment.MachineName);

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(30)
});

app.MapGet("/api/health", () => Results.Ok(new
{
    status = "running",
    tls = true
}));

app.Map("/ws", (HttpContext context) =>
    wsHandler.HandleAsync(context, app.Lifetime.ApplicationStopping));

app.Lifetime.ApplicationStarted.Register(() =>
{
    Console.WriteLine();
    Console.WriteLine("============================================================");
    Console.WriteLine("  Project Nexus — Subphase 3B Encrypted Host (TLS / WSS)");
    Console.WriteLine("============================================================");
    Console.WriteLine($"  Listening on       : {string.Join(", ", app.Urls)}");
    Console.WriteLine($"  TLS Cert SHA-256   : {fingerprint}");
    Console.WriteLine($"  Host Device ID     : {hostDeviceId}");
    Console.WriteLine($"  Data Directory     : {dataDir}");
    Console.WriteLine("------------------------------------------------------------");
    Console.WriteLine("  SECURITY NOTICE:");
    Console.WriteLine("  - HTTPS / WSS only (TLS 1.2 / 1.3). Plain HTTP is disabled.");
    Console.WriteLine("  - Device authentication is deferred to Subphase 3C.");
    Console.WriteLine("============================================================");
    Console.WriteLine();
});

app.Run();
return 0;

static string[] ResolveConfiguredUrls(List<string> cliArgs, string defaultUrl)
{
    for (var i = 0; i < cliArgs.Count; i++)
    {
        if (cliArgs[i].StartsWith("--urls=", StringComparison.OrdinalIgnoreCase))
        {
            return cliArgs[i]["--urls=".Length..].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        if (string.Equals(cliArgs[i], "--urls", StringComparison.OrdinalIgnoreCase) && i + 1 < cliArgs.Count)
        {
            return cliArgs[i + 1].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
    }

    var envUrls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
    if (!string.IsNullOrWhiteSpace(envUrls))
    {
        return envUrls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    return [defaultUrl];
}
