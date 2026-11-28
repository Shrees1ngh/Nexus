using System.Net;
using System.Net.NetworkInformation;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Nexus.Core.Networking;
using Nexus.Host.Discovery;
using Nexus.Host.Pairing;

namespace Nexus.Host.Transport;

/// <summary>
/// Serialized, supervised Kestrel host coordinator for explicit --lan mode.
/// Handles LAN IP/interface changes without wildcard fallbacks, enforces bounded shutdown
/// deadlines, retries temporary bind failures, and starts mDNS only after Kestrel is listening.
/// </summary>
public sealed class SupervisedLanHost : IDisposable
{
    public static readonly TimeSpan ShutdownDeadline = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan RebindDebounce = TimeSpan.FromMilliseconds(1500);

    private readonly int _port;
    private readonly string _hostDeviceId;
    private readonly string _hostName;
    private readonly X509Certificate2 _hostCert;
    private readonly SecureWebSocketHandler _wsHandler;
    private readonly PairingManager _pairingManager;
    private readonly PairingQrImageManager _qrImageManager;
    private readonly string[] _aspNetArgs;
    private readonly Func<IReadOnlyList<IPAddress>> _getActiveLanIps;
    private readonly Func<string[], Task<WebApplication>>? _customHostStarter;

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _debounceLock = new();
    private CancellationTokenSource? _debounceCts;
    private CancellationTokenSource? _appStoppingCts;

    private WebApplication? _currentApp;
    private MdnsAdvertiser? _currentMdns;
    private string[] _currentUrls = [];
    private bool _disposed;

    public SupervisedLanHost(
        int port,
        string hostDeviceId,
        string hostName,
        X509Certificate2 hostCert,
        SecureWebSocketHandler wsHandler,
        PairingManager pairingManager,
        PairingQrImageManager qrImageManager,
        string[] aspNetArgs,
        Func<IReadOnlyList<IPAddress>>? getActiveLanIps = null,
        Func<string[], Task<WebApplication>>? customHostStarter = null)
    {
        _port = port;
        _hostDeviceId = hostDeviceId;
        _hostName = hostName;
        _hostCert = hostCert;
        _wsHandler = wsHandler;
        _pairingManager = pairingManager;
        _qrImageManager = qrImageManager;
        _aspNetArgs = aspNetArgs;
        _getActiveLanIps = getActiveLanIps ?? LanAddressFilter.GetActiveSystemLanIpv4Addresses;
        _customHostStarter = customHostStarter;
    }

    public IReadOnlyList<string> CurrentUrls
    {
        get { lock (_debounceLock) { return _currentUrls; } }
    }

    public bool IsMdnsAdvertising => _currentMdns?.IsAdvertising ?? false;
    public IReadOnlyList<(IPAddress Address, int Port)> AdvertisedEndpoints =>
        _currentMdns?.AdvertisedEndpoints ?? [];

    public async Task StartAsync(CancellationToken appStoppingToken)
    {
        _appStoppingCts = CancellationTokenSource.CreateLinkedTokenSource(appStoppingToken);
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        await RebindCoreAsync(isInitialStart: true, _appStoppingCts.Token);
    }

    public async Task StopAsync()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        lock (_debounceLock)
        {
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = null;
        }

        await _lifecycleLock.WaitAsync();
        try
        {
            await StopCurrentInstanceLockedAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public Task TriggerRebindCheckAsync(CancellationToken ct = default) =>
        RebindCoreAsync(isInitialStart: false, ct);

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        var stoppingToken = _appStoppingCts?.Token ?? CancellationToken.None;
        if (_disposed || stoppingToken.IsCancellationRequested) return;

        CancellationToken token;
        lock (_debounceLock)
        {
            if (_disposed) return;
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            token = _debounceCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(RebindDebounce, token);
                await RebindCoreAsync(isInitialStart: false, token);
            }
            catch (OperationCanceledException)
            {
                // Debounced by newer network change or shutdown.
            }
        }, token);
    }

    private async Task RebindCoreAsync(bool isInitialStart, CancellationToken ct)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            if (_disposed || ct.IsCancellationRequested) return;

            var lanIps = _getActiveLanIps();
            if (!isInitialStart && !LanAddressFilter.HaveLanAddressesChanged(lanIps, _currentUrls, _port))
            {
                return;
            }

            if (!isInitialStart)
            {
                Console.WriteLine();
                Console.WriteLine("[Host] LAN address change detected; rebinding listener...");
                if (_pairingManager.CancelActiveSession())
                {
                    _qrImageManager.Cleanup();
                    Console.WriteLine("[Host] Invalidated pending pairing session due to LAN IP change.");
                }
            }

            await StopCurrentInstanceLockedAsync();

            if (lanIps.Count == 0)
            {
                lock (_debounceLock) { _currentUrls = []; }
                Console.WriteLine("[Host] No active non-virtual private LAN IPv4 interface; listener paused (will resume on Wi-Fi/LAN recovery).");
                return;
            }

            var targetUrls = lanIps.Select(ip => $"https://{ip}:{_port}").ToArray();
            int[] retryDelaysMs = [1000, 2000, 4000];

            for (int attempt = 0; attempt <= retryDelaysMs.Length; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                WebApplication? app = null;
                try
                {
                    app = _customHostStarter is not null
                        ? await _customHostStarter(targetUrls)
                        : await BuildAndStartKestrelAsync(targetUrls, ct);

                    var boundUrls = app.Urls.Count > 0 ? app.Urls.ToArray() : targetUrls;
                    var mdns = new MdnsAdvertiser(_hostDeviceId, _hostName, () => boundUrls, _getActiveLanIps);
                    mdns.Start();

                    _currentApp = app;
                    _currentMdns = mdns;
                    lock (_debounceLock) { _currentUrls = boundUrls; }

                    Console.WriteLine($"[Host] Listening on: {string.Join(", ", boundUrls)}");
                    return;
                }
                catch (OperationCanceledException)
                {
                    if (app is not null) await DisposeAppSafelyAsync(app);
                    throw;
                }
                catch (Exception ex)
                {
                    if (app is not null) await DisposeAppSafelyAsync(app);
                    if (attempt < retryDelaysMs.Length)
                    {
                        var delay = retryDelaysMs[attempt];
                        Console.WriteLine($"[Host] Bind failed ({ex.Message}); retrying in {delay}ms...");
                        await Task.Delay(delay, ct);
                    }
                    else
                    {
                        Console.WriteLine($"[Host] Failed to bind LAN listener after retries: {ex.Message}");
                    }
                }
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task<WebApplication> BuildAndStartKestrelAsync(string[] urls, CancellationToken ct)
    {
        var builder = WebApplication.CreateBuilder(_aspNetArgs);
        builder.WebHost.UseUrls(urls);
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.ConfigureHttpsDefaults(https =>
            {
                https.ServerCertificate = _hostCert;
                https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
            });
        });

        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(30)
        });

        app.MapGet("/api/health", () => Results.Ok(new
        {
            status = "running",
            tls = true
        }));

        var stoppingToken = _appStoppingCts?.Token ?? ct;
        app.Map("/ws", (HttpContext context) => _wsHandler.HandleAsync(context, stoppingToken));

        await app.StartAsync(ct);
        return app;
    }

    private async Task StopCurrentInstanceLockedAsync()
    {
        var mdns = _currentMdns;
        _currentMdns = null;
        try { mdns?.Dispose(); } catch { }

        var app = _currentApp;
        _currentApp = null;
        if (app is not null)
        {
            await DisposeAppSafelyAsync(app);
        }
    }

    private static async Task DisposeAppSafelyAsync(WebApplication app)
    {
        try
        {
            using var stopCts = new CancellationTokenSource(ShutdownDeadline);
            await app.StopAsync(stopCts.Token);
        }
        catch
        {
            // Bounded shutdown deadline reached or already stopped.
        }
        try
        {
            await app.DisposeAsync();
        }
        catch
        {
            // Ignore disposal errors.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        _appStoppingCts?.Cancel();
        _appStoppingCts?.Dispose();
        _lifecycleLock.Dispose();
    }
}
