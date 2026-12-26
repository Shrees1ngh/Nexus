using System.Runtime.Versioning;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Calls;
using Windows.Devices.Enumeration;

namespace Nexus.Runtime.Calls;

public enum RegistrationStatus
{
    NotRegistered,
    Registered,
    Unknown
}

public sealed record PhoneLineTransportCandidate(string DeviceId, string Name);

public sealed record CallTransportResult(bool Registered, bool? TransportConnected, string Reason)
{
    public static CallTransportResult Claimed(bool transportConnected) =>
        new(
            Registered: true,
            TransportConnected: transportConnected,
            Reason: transportConnected
                ? "Call audio ready on this PC"
                : "Call audio ready on this PC (Windows routes audio during calls)");

    public static CallTransportResult NotClaimed(string reason) =>
        new(Registered: false, TransportConnected: null, Reason: reason);
}

/// <summary>
/// Registers this Windows app for the Bluetooth Hands-Free (HFP) phone-line transport role
/// via <see cref="PhoneLineTransportDevice"/> so Windows natively routes cellular call audio
/// between the paired Android phone and the PC's default Communications speaker/microphone.
///
/// Discovery works unpackaged; <c>RegisterApp()</c> requires MSIX package identity with
/// the <c>phoneLineTransportManagement</c> restricted capability.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class CallTransportService : IDisposable
{
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private PhoneLineTransportDevice? _device;
    private string? _registeredDeviceId;
    private bool _disposed;

    public CallTransportService(Action<string>? log = null)
    {
        _log = log;
    }

    public string? RegisteredDeviceId
    {
        get { lock (_gate) return _registeredDeviceId; }
    }

    /// <summary>
    /// Guarded tri-state check of whether this app currently holds the hands-free transport role.
    /// </summary>
    public RegistrationStatus ReadRegistration()
    {
        PhoneLineTransportDevice? dev;
        lock (_gate) dev = _device;
        if (dev is null)
        {
            return RegistrationStatus.NotRegistered;
        }

        try
        {
            return dev.IsRegistered() ? RegistrationStatus.Registered : RegistrationStatus.NotRegistered;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[CallsHFP] Could not read transport registration: {ex.GetType().Name}: {ex.Message}");
            return RegistrationStatus.Unknown;
        }
    }

    /// <summary>
    /// Lists all paired phones exposing a <see cref="PhoneLineTransportDevice"/>.
    /// Works both packaged and unpackaged.
    /// </summary>
    public async Task<IReadOnlyList<PhoneLineTransportCandidate>> FindTransportsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var selector = PhoneLineTransportDevice.GetDeviceSelector();
        var devices = await DeviceInformation.FindAllAsync(selector).AsTask(ct);

        var candidates = new List<PhoneLineTransportCandidate>(devices.Count);
        foreach (var device in devices)
        {
            candidates.Add(new PhoneLineTransportCandidate(device.Id, device.Name ?? string.Empty));
        }

        return candidates;
    }

    /// <summary>
    /// Selects the transport matching the paired Android device name, preferring exact then fuzzy match,
    /// and falling back to a single candidate when only one phone is paired.
    /// </summary>
    public static PhoneLineTransportCandidate? SelectMatchingTransport(
        IReadOnlyList<PhoneLineTransportCandidate> candidates,
        string? targetDeviceName)
    {
        if (candidates.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(targetDeviceName))
        {
            var trimmed = targetDeviceName.Trim();
            var exact = candidates.FirstOrDefault(c =>
                string.Equals(c.Name, trimmed, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;

            var fuzzy = candidates.FirstOrDefault(c =>
                c.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains(c.Name, StringComparison.OrdinalIgnoreCase));
            if (fuzzy is not null) return fuzzy;
        }

        return candidates.Count == 1 ? candidates[0] : null;
    }

    /// <summary>
    /// Claims the HFP hands-free role on the given transport device.
    /// Always calls <c>RequestAccessAsync()</c> before <c>RegisterApp()</c> and grades success
    /// strictly on <c>IsRegistered()</c> rather than <c>ConnectAsync()</c>'s return value.
    /// </summary>
    public async Task<CallTransportResult> ConnectAsync(string transportDeviceId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(transportDeviceId))
        {
            return CallTransportResult.NotClaimed("No Bluetooth phone transport ID available.");
        }

        if (!PackageIdentity.HasPackageIdentity)
        {
            return CallTransportResult.NotClaimed(
                "Call audio needs the packaged Nexus app (MSIX) to register with Windows.");
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return CallTransportResult.NotClaimed("Call transport service is shutting down.");
            }
        }

        // If already registered on this exact device, avoid unnecessary unregister/re-register flaps.
        if (string.Equals(RegisteredDeviceId, transportDeviceId, StringComparison.OrdinalIgnoreCase) &&
            ReadRegistration() == RegistrationStatus.Registered)
        {
            return CallTransportResult.Claimed(transportConnected: true);
        }

        Disconnect();

        bool registered = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            var dev = PhoneLineTransportDevice.FromId(transportDeviceId);
            if (dev is null)
            {
                return CallTransportResult.NotClaimed("Windows returned no phone-line transport for this device.");
            }

            // Store before any await so a concurrent Disconnect() can still unregister cleanly.
            lock (_gate)
            {
                if (_disposed) return CallTransportResult.NotClaimed("Call transport service disposed.");
                _device = dev;
                _registeredDeviceId = transportDeviceId;
            }

            bool alreadyRegistered = dev.IsRegistered();
            _log?.Invoke($"[CallsHFP] PhoneLineTransportDevice resolved; IsRegistered={alreadyRegistered}.");

            ProbeLimitedAccessFeature();

            // RequestAccessAsync MUST precede RegisterApp; calling RegisterApp directly throws E_ACCESSDENIED.
            var access = await dev.RequestAccessAsync().AsTask(ct);
            _log?.Invoke($"[CallsHFP] PhoneLineTransportDevice.RequestAccessAsync -> {access}.");

            if (access != DeviceAccessStatus.Allowed)
            {
                return CallTransportResult.NotClaimed(
                    $"Windows denied Bluetooth Hands-Free access ({access}).");
            }

            if (!alreadyRegistered)
            {
                try
                {
                    dev.RegisterApp();
                    bool nowRegistered = dev.IsRegistered();
                    _log?.Invoke($"[CallsHFP] RegisterApp completed; IsRegistered(same)={nowRegistered}.");
                    registered = nowRegistered;
                }
                catch (Exception regEx)
                {
                    _log?.Invoke($"[CallsHFP] RegisterApp threw {regEx.GetType().Name} (HR=0x{regEx.HResult:X8}): {regEx.Message}");
                }
            }
            else
            {
                registered = true;
            }

            bool connected = false;
            try
            {
                connected = await dev.ConnectAsync().AsTask(ct);
                _log?.Invoke($"[CallsHFP] ConnectAsync -> {connected}.");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception connEx)
            {
                _log?.Invoke($"[CallsHFP] ConnectAsync threw {connEx.GetType().Name} (HR=0x{connEx.HResult:X8}): {connEx.Message}");
            }

            if (!registered)
            {
                try
                {
                    var freshDev = PhoneLineTransportDevice.FromId(transportDeviceId);
                    bool freshReg = freshDev is not null && freshDev.IsRegistered();
                    _log?.Invoke($"[CallsHFP] Post-ConnectAsync IsRegistered(same)={dev.IsRegistered()}, IsRegistered(fresh)={freshReg}.");
                    registered = freshReg;
                }
                catch (Exception reEx)
                {
                    _log?.Invoke($"[CallsHFP] Post-ConnectAsync IsRegistered check threw {reEx.GetType().Name} (HR=0x{reEx.HResult:X8}): {reEx.Message}");
                }

                if (!registered)
                {
                    return CallTransportResult.NotClaimed(
                        "Windows did not grant the Bluetooth Hands-Free role to Nexus.");
                }
            }

            return CallTransportResult.Claimed(connected);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[CallsHFP] CallTransportService.ConnectAsync failed: {ex.GetType().Name}: {ex.Message}");
            return new CallTransportResult(
                Registered: registered,
                TransportConnected: null,
                Reason: registered
                    ? "Call audio ready on this PC"
                    : $"Call audio setup failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Releases the hands-free transport role. Call only when the user explicitly disables calls,
    /// switches phones, or the app shuts down — do not release on temporary phone disconnects.
    /// </summary>
    public void Disconnect()
    {
        PhoneLineTransportDevice? dev;
        lock (_gate)
        {
            dev = _device;
            _device = null;
            _registeredDeviceId = null;
        }

        if (dev is null) return;

        try
        {
            if (dev.IsRegistered())
            {
                dev.UnregisterApp();
                _log?.Invoke("[CallsHFP] Unregistered PhoneLineTransportDevice role.");
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[CallsHFP] UnregisterApp warning: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Diagnostic-only probe to report whether Windows enforces a Limited Access Feature gate on
    /// <see cref="PhoneLineTransportDevice"/>. Passes an intentionally invalid token so it cannot unlock anything.
    /// </summary>
    private void ProbeLimitedAccessFeature()
    {
        const string featureId = "com.microsoft.windows.applicationmodel.phonelinetransportdevice_v1";
        try
        {
            var result = LimitedAccessFeatures.TryUnlockFeature(
                featureId,
                "NEXUS-DIAGNOSTIC-PROBE-INVALID-TOKEN",
                "Nexus diagnostic probe");
            _log?.Invoke($"[CallsHFP] LimitedAccessFeatures({featureId}) -> {result.Status}.");
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[CallsHFP] LimitedAccessFeatures probe threw {ex.GetType().Name} (HR=0x{ex.HResult:X8}): {ex.Message}");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Disconnect();
    }
}
