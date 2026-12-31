using System.Net;
using System.Net.NetworkInformation;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;
using Nexus.Core.Networking;
using Nexus.Core.Protocol;
using Nexus.Host.Discovery;
using Nexus.Host.Pairing;
using Nexus.Host.Transfers;
using Nexus.Runtime;
using Nexus.Runtime.Audio;
using Nexus.Runtime.PcDisplay;
using Nexus.Runtime.ScreenMirror;
using Nexus.Runtime.Webcam;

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
    private readonly Func<string, Action<string>?, IBlePresenceAdvertiser>? _bleAdvertiserFactory;
    private readonly Action<string>? _log;
    private readonly FileTransferEngine? _fileTransferEngine;
    private readonly WebcamStreamingService? _webcamStreamingService;
    private readonly AudioBridgeService? _audioBridgeService;
    private readonly ScreenMirrorService? _screenMirrorService;
    private readonly PcDisplayCastService? _pcDisplayCastService;

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _debounceLock = new();
    private CancellationTokenSource? _debounceCts;
    private CancellationTokenSource? _appStoppingCts;

    private WebApplication? _currentApp;
    private MdnsAdvertiser? _currentMdns;
    private HostAnnouncementBroadcaster? _currentBroadcaster;
    private CancellationTokenSource? _currentInstanceCts;
    private string[] _currentUrls = [];
    private HostLifecycleState _lifecycleState = HostLifecycleState.Stopped;
    private string? _lastError;
    private bool _disposed;
    private int _partialBindRetries;
    private const int MaxPartialBindRetries = 5;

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
        Func<string[], Task<WebApplication>>? customHostStarter = null,
        Action<string>? log = null,
        Func<string, Action<string>?, IBlePresenceAdvertiser>? bleAdvertiserFactory = null,
        FileTransferEngine? fileTransferEngine = null,
        WebcamStreamingService? webcamStreamingService = null,
        AudioBridgeService? audioBridgeService = null,
        ScreenMirrorService? screenMirrorService = null,
        PcDisplayCastService? pcDisplayCastService = null)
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
        _log = log;
        _bleAdvertiserFactory = bleAdvertiserFactory;
        _fileTransferEngine = fileTransferEngine;
        _webcamStreamingService = webcamStreamingService;
        _audioBridgeService = audioBridgeService;
        _screenMirrorService = screenMirrorService;
        _pcDisplayCastService = pcDisplayCastService;
    }

    public event Action? StateChanged;

    public HostLifecycleState LifecycleState
    {
        get { lock (_debounceLock) { return _lifecycleState; } }
    }

    public string? LastError
    {
        get { lock (_debounceLock) { return _lastError; } }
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
        if (OperatingSystem.IsWindows())
        {
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
        }
        await RebindCoreAsync(isInitialStart: true, _appStoppingCts.Token);
    }

    public async Task StopAsync()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        if (OperatingSystem.IsWindows())
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        }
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
            UpdateState(HostLifecycleState.Stopped, null);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            _log?.Invoke("[Host] Windows resumed from sleep; scheduling LAN listener & discovery refresh.");
            OnNetworkAddressChanged(sender, EventArgs.Empty);
        }
    }

    private void UpdateState(HostLifecycleState state, string? error)
    {
        lock (_debounceLock)
        {
            _lifecycleState = state;
            _lastError = error;
        }
        var handler = StateChanged;
        if (handler is not null)
        {
            try { handler(); } catch { }
        }
    }

    public Task TriggerRebindCheckAsync(CancellationToken ct = default) =>
        RebindCoreAsync(isInitialStart: false, ct);

    private void ScheduleDeferredRebind(TimeSpan delay)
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
                await Task.Delay(delay, token);
                await RebindCoreAsync(isInitialStart: false, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                // Coalesced by newer network change or shutdown.
            }
        }, token);
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        _partialBindRetries = 0;
        ScheduleDeferredRebind(RebindDebounce);
    }

    private async Task RebindCoreAsync(bool isInitialStart, CancellationToken ct)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            if (_disposed || ct.IsCancellationRequested) return;

            var lanIps = _getActiveLanIps();
            if (!isInitialStart && _currentApp is not null && !LanAddressFilter.HaveLanAddressesChanged(lanIps, _currentUrls, _port))
            {
                return;
            }

            // Do not tear down Kestrel (killing active phone connections) when a secondary virtual
            // adapter such as Windows Wi-Fi Direct (192.168.137.1) flaps while an existing bound IP
            // is still active and serving authenticated sessions.
            if (!isInitialStart && _currentApp is not null && _wsHandler.GetAuthenticatedSessions().Count > 0)
            {
                var currentIps = _currentUrls
                    .Select(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) && IPAddress.TryParse(uri.Host, out var ip) ? ip : null)
                    .Where(ip => ip is not null)
                    .Select(ip => ip!.ToString())
                    .ToHashSet(StringComparer.Ordinal);
                var activeIps = lanIps.Select(ip => ip.ToString()).ToHashSet(StringComparer.Ordinal);
                if (currentIps.Overlaps(activeIps))
                {
                    _log?.Invoke("[Host] Secondary LAN adapter changed while an authenticated session is active; keeping listener bound.");
                    return;
                }
            }

            if (!isInitialStart)
            {
                _log?.Invoke("[Host] LAN address change detected; rebinding listener...");
                if (_pairingManager.CancelActiveSession())
                {
                    _qrImageManager.Cleanup();
                    _log?.Invoke("[Host] Invalidated pending pairing session due to LAN IP change.");
                }
            }

            await StopCurrentInstanceLockedAsync();

            if (lanIps.Count == 0)
            {
                lock (_debounceLock) { _currentUrls = []; }
                _log?.Invoke("[Host] No active non-virtual private LAN IPv4 interface; listener paused (will resume on Wi-Fi/LAN recovery).");
                UpdateState(HostLifecycleState.PausedNoLan, null);
                return;
            }

            var bindableIps = lanIps.Where(ip => CanBindTcp(ip, _port)).ToList();
            if (bindableIps.Count > 0 && bindableIps.Count < lanIps.Count)
            {
                var skipped = lanIps.Where(ip => !bindableIps.Contains(ip)).Select(ip => ip.ToString());
                if (_partialBindRetries < MaxPartialBindRetries)
                {
                    _partialBindRetries++;
                    var delay = TimeSpan.FromMilliseconds(Math.Min(1500 * (1 << (_partialBindRetries - 1)), 30_000));
                    _log?.Invoke($"[Host] Skipping unready interface IP(s): {string.Join(", ", skipped)}; scheduling bounded recheck ({_partialBindRetries}/{MaxPartialBindRetries}) in {delay.TotalSeconds:0.#}s.");
                    ScheduleDeferredRebind(delay);
                }
                else
                {
                    _log?.Invoke($"[Host] Skipping persistently unready interface IP(s): {string.Join(", ", skipped)}; max rechecks reached until network changes.");
                }
                lanIps = bindableIps;
            }
            else
            {
                _partialBindRetries = 0;
            }

            var targetUrls = lanIps.Select(ip => $"https://{ip}:{_port}").ToArray();
            int[] retryDelaysMs = [1000, 2000, 4000];

            for (int attempt = 0; attempt <= retryDelaysMs.Length; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                WebApplication? app = null;
                MdnsAdvertiser? mdns = null;
                HostAnnouncementBroadcaster? broadcaster = null;
                CancellationTokenSource? instanceCts = null;
                try
                {
                    instanceCts = CancellationTokenSource.CreateLinkedTokenSource(_appStoppingCts?.Token ?? ct);
                    app = _customHostStarter is not null
                        ? await _customHostStarter(targetUrls)
                        : await BuildAndStartKestrelAsync(targetUrls, instanceCts.Token);

                    var boundUrls = app.Urls.Count > 0 ? app.Urls.ToArray() : targetUrls;
                    var instanceId = Guid.NewGuid().ToString("N")[..12];
                    mdns = new MdnsAdvertiser(_hostDeviceId, _hostName, () => boundUrls, _getActiveLanIps, _log, instanceId);
                    mdns.Start();
                    broadcaster = new HostAnnouncementBroadcaster(_hostDeviceId, _hostName, _port, _log, instanceId);
                    broadcaster.Start(lanIps);

                    _currentInstanceCts = instanceCts;
                    _currentApp = app;
                    _currentMdns = mdns;
                    _currentBroadcaster = broadcaster;
                    lock (_debounceLock) { _currentUrls = boundUrls; }

                    _log?.Invoke($"[Host] Listening on: {string.Join(", ", boundUrls)}");
                    UpdateState(HostLifecycleState.Running, null);
                    return;
                }
                catch (OperationCanceledException)
                {
                    try { broadcaster?.Dispose(); } catch { }
                    try { mdns?.Dispose(); } catch { }
                    instanceCts?.Dispose();
                    if (app is not null) await DisposeAppSafelyAsync(app);
                    throw;
                }
                catch (Exception ex)
                {
                    try { broadcaster?.Dispose(); } catch { }
                    try { mdns?.Dispose(); } catch { }
                    instanceCts?.Dispose();
                    if (app is not null) await DisposeAppSafelyAsync(app);
                    if (attempt < retryDelaysMs.Length)
                    {
                        var delay = retryDelaysMs[attempt];
                        _log?.Invoke($"[Host] Bind failed ({ex.Message}); retrying in {delay}ms...");
                        await Task.Delay(delay, ct);
                    }
                    else
                    {
                        _log?.Invoke($"[Host] Failed to bind LAN listener after retries: {ex.Message}");
                        UpdateState(HostLifecycleState.BindFailed, ex.Message);
                    }
                }
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private static bool CanBindTcp(IPAddress ip, int port)
    {
        try
        {
            using var socket = new System.Net.Sockets.Socket(ip.AddressFamily, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
            socket.Bind(new IPEndPoint(ip, port));
            return true;
        }
        catch
        {
            return false;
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

        var stoppingToken = ct;
        app.Map("/ws", (HttpContext context) => _wsHandler.HandleAsync(context, stoppingToken));
        if (_webcamStreamingService is not null)
        {
            app.Map(WebcamProtocolConstants.WebSocketVideoPath, (HttpContext context) =>
                _webcamStreamingService.HandleWebSocketAsync(context, stoppingToken));
        }
        if (_audioBridgeService is not null)
        {
            app.Map(AudioBridgeProtocolConstants.WebSocketAudioPath, (HttpContext context) =>
                _audioBridgeService.HandleWebSocketAsync(context, stoppingToken));
        }
        if (_screenMirrorService is not null)
        {
            app.Map(ScreenMirrorProtocolConstants.WebSocketScreenPath, (HttpContext context) =>
                _screenMirrorService.HandleWebSocketAsync(context, stoppingToken));
        }
        if (_pcDisplayCastService is not null)
        {
            app.Map(PcDisplayProtocolConstants.WebSocketDisplayPath, (HttpContext context) =>
                _pcDisplayCastService.HandleWebSocketAsync(context, stoppingToken));
        }
        if (_fileTransferEngine is not null)
        {
            app.MapPut("/api/files/upload/{transferId}", (HttpContext context, string transferId) =>
                _fileTransferEngine.HandleUploadAsync(context, transferId, stoppingToken));
            app.MapGet("/api/files/download/{transferId}", (HttpContext context, string transferId) =>
                _fileTransferEngine.HandleDownloadAsync(context, transferId, stoppingToken));
        }

        await app.StartAsync(ct);
        return app;
    }

    private async Task StopCurrentInstanceLockedAsync()
    {
        var instanceCts = _currentInstanceCts;
        _currentInstanceCts = null;
        if (instanceCts is not null)
        {
            try { instanceCts.Cancel(); } catch (ObjectDisposedException) { }
        }

        var mdns = _currentMdns;
        _currentMdns = null;
        try { mdns?.Dispose(); } catch { }

        var broadcaster = _currentBroadcaster;
        _currentBroadcaster = null;
        try { broadcaster?.Dispose(); } catch { }

        var app = _currentApp;
        _currentApp = null;
        if (app is not null)
        {
            await DisposeAppSafelyAsync(app);
        }

        try { instanceCts?.Dispose(); } catch { }
        lock (_debounceLock) { _currentUrls = []; }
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
        lock (_debounceLock)
        {
            try { _debounceCts?.Cancel(); } catch { }
            try { _debounceCts?.Dispose(); } catch { }
            _debounceCts = null;
        }
        try { _currentInstanceCts?.Cancel(); } catch { }
        try { _currentInstanceCts?.Dispose(); } catch { }
        _currentInstanceCts = null;
        try { _appStoppingCts?.Cancel(); } catch { }
        try { _appStoppingCts?.Dispose(); } catch { }
        _appStoppingCts = null;
        try { _currentMdns?.Dispose(); } catch { }
        _currentMdns = null;
        try { _lifecycleLock.Dispose(); } catch { }
    }
}
