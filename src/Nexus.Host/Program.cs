using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using Nexus.Core.Protocol;
using QRCoder;
using Nexus.Host.Pairing;
using Nexus.Host.Security;
using Nexus.Host.Storage;
using Nexus.Host.Transport;

const string DefaultHttpsUrl = "https://127.0.0.1:5443";

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("Nexus.Host Subphase 3C requires Windows for DPAPI protection.");
    return 1;
}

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
using var hostIdentity = HostIdentityManager.LoadOrCreate(dataDir);
using var qrImageManager = new PairingQrImageManager(dataDir);
var fingerprint = CertificateManager.ComputeSha256Fingerprint(hostCert);
var hostDeviceId = hostIdentity.DeviceId;
var deviceStore = new TrustedDeviceStore(Path.Combine(dataDir, "nexus.db"));

var pendingApprovals = new ConcurrentDictionary<string, TaskCompletionSource<bool>>();

var pairingManager = new PairingManager(
    hostIdentity,
    Environment.MachineName,
    fingerprint,
    deviceStore,
    async (req, ct) =>
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingApprovals[req.PairingId] = tcs;

        Console.WriteLine();
        Console.WriteLine("============================================================");
        Console.WriteLine("  PAIRING APPROVAL REQUIRED");
        Console.WriteLine($"  Device Name : {req.DeviceName} ({req.DeviceKind})");
        Console.WriteLine($"  Device ID   : {req.DeviceId}");
        Console.WriteLine($"  Pairing ID  : {req.PairingId}");
        Console.WriteLine($"  Type 'approve {req.PairingId}' or 'reject {req.PairingId}' (60s timeout):");
        Console.WriteLine("============================================================");
        Console.Write("> ");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
        using var reg = timeoutCts.Token.Register(() => tcs.TrySetResult(false));

        try
        {
            return await tcs.Task;
        }
        finally
        {
            pendingApprovals.TryRemove(req.PairingId, out _);
        }
    },
    onSessionClosed: pairingId => qrImageManager.Cleanup(pairingId));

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
var wsHandler = new SecureWebSocketHandler(
    hostDeviceId,
    Environment.MachineName,
    fingerprint,
    deviceStore,
    pairingManager);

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
    Console.WriteLine("  Project Nexus — Subphase 3C Encrypted Host");
    Console.WriteLine("============================================================");
    Console.WriteLine($"  Listening on       : {string.Join(", ", app.Urls)}");
    Console.WriteLine($"  TLS Cert SHA-256   : {fingerprint}");
    Console.WriteLine($"  Host Device ID     : {hostDeviceId}");
    Console.WriteLine($"  Data Directory     : {dataDir}");
    Console.WriteLine("------------------------------------------------------------");
    Console.WriteLine("  Commands: pair [--terminal] | cancel | devices | revoke <id> | approve <id> | reject <id> | quit");
    Console.WriteLine("============================================================");
    Console.Write("> ");

    app.Lifetime.ApplicationStopping.Register(() => qrImageManager.Cleanup());
    _ = Task.Run(() => RunConsoleLoop(app, wsHandler, pairingManager, qrImageManager, deviceStore, pendingApprovals));
});

app.Run();
return 0;

static void RunConsoleLoop(
    WebApplication app,
    SecureWebSocketHandler wsHandler,
    PairingManager pairingManager,
    PairingQrImageManager qrImageManager,
    TrustedDeviceStore store,
    ConcurrentDictionary<string, TaskCompletionSource<bool>> pendingApprovals)
{
    while (!app.Lifetime.ApplicationStopping.IsCancellationRequested)
    {
        var line = Console.ReadLine()?.Trim();
        if (line is null) break;
        if (line.Length == 0) { Console.Write("> "); continue; }

        var parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var cmd = parts[0].ToLowerInvariant();
        var arg = parts.Length > 1 ? parts[1] : null;

        switch (cmd)
        {
            case "pair":
            {
                var useTerminal = string.Equals(arg, "--terminal", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(arg, "--ascii", StringComparison.OrdinalIgnoreCase);
                var endpoints = BuildWssEndpoints(app.Urls);
                var payload = pairingManager.CreatePairingSession(endpoints);
                var json = JsonSerializer.Serialize(payload, ProtocolJson.Options);

                Console.WriteLine();
                Console.WriteLine($"  Pairing session created (ID: {payload.PairingId}, expires in 2 minutes).");
                if (useTerminal)
                {
                    Console.WriteLine("  Scan QR code with Nexus Android app:");
                    Console.WriteLine(PairingQrImageManager.RenderTerminalFallback(json));
                }
                else
                {
                    var pngPath = qrImageManager.GeneratePngFile(payload.PairingId, json, PairingManager.DefaultPairingTtl);
                    if (PairingQrImageManager.TryOpenInDefaultViewer(pngPath, out var viewerErr))
                    {
                        Console.WriteLine($"  QR image opened in default Windows image viewer: {pngPath}");
                        Console.WriteLine("  (Image will be removed automatically after pairing, cancellation, or 2-minute expiry.)");
                    }
                    else
                    {
                        Console.WriteLine($"  Could not open default image viewer ({viewerErr}). Falling back to terminal QR:");
                        Console.WriteLine(PairingQrImageManager.RenderTerminalFallback(json));
                    }
                }
                Console.WriteLine();
                break;
            }
            case "cancel":
            {
                var cancelled = pairingManager.CancelActiveSession();
                qrImageManager.Cleanup();
                Console.WriteLine(cancelled ? "  Active pairing session cancelled and temporary QR image removed." : "  No active pairing session.");
                break;
            }
            case "devices":
            {
                var devices = store.ListDevices();
                if (devices.Count == 0)
                {
                    Console.WriteLine("  No paired devices.");
                }
                else
                {
                    foreach (var d in devices)
                    {
                        var status = d.RevokedAtUtc is null ? "TRUSTED" : $"REVOKED ({d.RevokedAtUtc:u})";
                        Console.WriteLine($"  - {d.DeviceName} [{d.DeviceKind}] | {d.DeviceId} | {status}");
                    }
                }
                break;
            }
            case "revoke" when !string.IsNullOrWhiteSpace(arg):
            {
                var ok = wsHandler.RevokeDeviceAndDisconnect(arg);
                Console.WriteLine(ok ? $"  Revoked and disconnected '{arg}'." : $"  Device '{arg}' not found or already revoked.");
                break;
            }
            case "approve" when !string.IsNullOrWhiteSpace(arg):
            {
                if (pendingApprovals.TryGetValue(arg, out var tcs))
                {
                    tcs.TrySetResult(true);
                    Console.WriteLine($"  Approved pairing '{arg}'.");
                }
                else
                {
                    Console.WriteLine($"  No pending approval for '{arg}'.");
                }
                break;
            }
            case "reject" when !string.IsNullOrWhiteSpace(arg):
            {
                if (pendingApprovals.TryGetValue(arg, out var tcs))
                {
                    tcs.TrySetResult(false);
                    Console.WriteLine($"  Rejected pairing '{arg}'.");
                }
                else
                {
                    Console.WriteLine($"  No pending approval for '{arg}'.");
                }
                break;
            }
            case "quit":
            case "exit":
                app.Lifetime.StopApplication();
                return;
            default:
                Console.WriteLine("  Unknown command. Use: pair | devices | revoke <id> | approve <id> | reject <id> | quit");
                break;
        }
        Console.Write("> ");
    }
}

static IReadOnlyList<string> BuildWssEndpoints(ICollection<string> urls)
{
    var list = new List<string>();
    foreach (var url in urls)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) continue;
        if (uri.Host is "0.0.0.0" or "[::]" or "*")
        {
            foreach (var ip in GetLanIpv4Addresses())
            {
                list.Add($"wss://{ip}:{uri.Port}/ws");
            }
        }
        else
        {
            list.Add($"wss://{uri.Host}:{uri.Port}/ws");
        }
    }
    return list;
}

static IEnumerable<string> GetLanIpv4Addresses()
{
    foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
    {
        if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            continue;
        foreach (var addr in ni.GetIPProperties().UnicastAddresses)
        {
            if (addr.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(addr.Address))
            {
                yield return addr.Address.ToString();
            }
        }
    }
}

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
