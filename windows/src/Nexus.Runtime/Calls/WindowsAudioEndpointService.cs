using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Devices.Enumeration;
using Windows.Media.Devices;

namespace Nexus.Runtime.Calls;

public enum AudioEndpointFlow
{
    Render,
    Capture
}

public sealed record WindowsAudioEndpointInfo(
    string Id,
    string Name,
    AudioEndpointFlow Flow,
    Guid? ContainerId,
    string EnumeratorName,
    string ParentDeviceId,
    bool IsEnabled,
    bool IsActiveCoreAudio,
    bool IsDefaultCommunications,
    bool IsBluetoothHfpForPhone);

public sealed record VerifiedCallAudioRoute(
    bool IsBluetoothHfpAudioReady,
    WindowsAudioEndpointInfo? PhoneHfpRenderEndpoint,
    WindowsAudioEndpointInfo? PhoneHfpCaptureEndpoint,
    WindowsAudioEndpointInfo? TargetSpeakerEndpoint,
    WindowsAudioEndpointInfo? TargetMicrophoneEndpoint,
    IReadOnlyList<WindowsAudioEndpointInfo> AvailableSpeakers,
    IReadOnlyList<WindowsAudioEndpointInfo> AvailableMicrophones,
    bool CanMuteMicrophone,
    bool IsMicrophoneMuted,
    string StatusSummary);

/// <summary>
/// Structural CoreAudio and WinRT endpoint discovery + safe hardware mute +
/// two-way WASAPI HFP audio relay without hardcoding OS endpoint friendly names.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class WindowsAudioEndpointService : IDisposable
{
    private const string PropContainerId = "System.Devices.ContainerId";
    private const string PropParent = "{4340A6C5-93FA-4706-972C-7B648008A5A7} 8";
    private const string PropEnumerator = "{A45C254E-DF1C-4EFD-8020-67D146A850E0} 24";
    private const string PropInterfaceEnabled = "System.Devices.InterfaceEnabled";
    private const string HfpAgServiceGuidToken = "0000111f-0000-1000-8000-00805f9b34fb";
    private const string BthHfpAudioParentToken = "BthHFPAudio";

    private static bool IsHfpParentId(string parentId) =>
        parentId.Contains(HfpAgServiceGuidToken, StringComparison.OrdinalIgnoreCase) ||
        parentId.Contains(BthHfpAudioParentToken, StringComparison.OrdinalIgnoreCase);

    private static readonly Guid ClsidMmDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly Guid IidIAudioClient = typeof(IAudioClient2).GUID;
    private static readonly Guid IidIAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    private static readonly Guid IidIAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    private static readonly Guid KsSubTypeIeeeFloat = new("00000003-0000-0010-8000-00AA00389B71");

    private const int ClsctxAll = 0x17;
    private const int EDataFlowRender = 0;
    private const int EDataFlowCapture = 1;
    private const int DeviceStateActive = 1;
    private const int SharedMode = 0;
    private const uint StreamFlagAutoConvert = 0x80000000;
    private const uint StreamFlagSrcQuality = 0x08000000;
    private const int DeviceStateMaskAll = 0x0000000F;
    private const int StgmRead = 0;

    private static readonly PropertyKey PkeyFriendlyName = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
    private static readonly PropertyKey PkeyEnumeratorName = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 24);
    private static readonly PropertyKey PkeyContainerId = new(new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"), 2);
    private static readonly PropertyKey PkeyParentId = new(new Guid("4340A6C5-93FA-4706-972C-7B648008A5A7"), 8);

    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private DeviceWatcher? _renderWatcher;
    private DeviceWatcher? _captureWatcher;
    private HfpRelayBridge? _activeRelay;
    private string? _nexusMutedEndpointId;
    private volatile bool _softMuteActive;
    private bool _disposed;

    public event Action? EndpointsChanged;

    public bool IsRelayStreaming
    {
        get { lock (_gate) return _activeRelay is { IsStreaming: true }; }
    }

    public bool IsPassingAudio
    {
        get { lock (_gate) return _activeRelay is { IsPassingAudio: true }; }
    }

    public bool IsRelayRunning
    {
        get
        {
            lock (_gate)
            {
                return _activeRelay is { IsAlive: true };
            }
        }
    }

    public WindowsAudioEndpointService(Action<string>? log = null)
    {
        _log = log;
    }

    public void StartWatching()
    {
        lock (_gate)
        {
            if (_disposed || _renderWatcher is not null) return;
            string[] props = [PropContainerId, PropParent, PropEnumerator, PropInterfaceEnabled];

            _renderWatcher = DeviceInformation.CreateWatcher(MediaDevice.GetAudioRenderSelector(), props);
            _renderWatcher.Added += OnEndpointEvent;
            _renderWatcher.Updated += OnEndpointUpdated;
            _renderWatcher.Removed += OnEndpointUpdated;
            _renderWatcher.Start();

            _captureWatcher = DeviceInformation.CreateWatcher(MediaDevice.GetAudioCaptureSelector(), props);
            _captureWatcher.Added += OnEndpointEvent;
            _captureWatcher.Updated += OnEndpointUpdated;
            _captureWatcher.Removed += OnEndpointUpdated;
            _captureWatcher.Start();
            MediaDevice.DefaultAudioRenderDeviceChanged += OnDefaultRenderChanged;
            MediaDevice.DefaultAudioCaptureDeviceChanged += OnDefaultCaptureChanged;
        }
    }

    private void OnEndpointEvent(DeviceWatcher sender, DeviceInformation args) => EndpointsChanged?.Invoke();
    private void OnEndpointUpdated(DeviceWatcher sender, DeviceInformationUpdate args) => EndpointsChanged?.Invoke();
    private void OnDefaultRenderChanged(object sender, DefaultAudioRenderDeviceChangedEventArgs args) => EndpointsChanged?.Invoke();
    private void OnDefaultCaptureChanged(object sender, DefaultAudioCaptureDeviceChangedEventArgs args) => EndpointsChanged?.Invoke();

    private const uint BufferFlagSilent = 0x2;

    public async Task<IReadOnlyList<WindowsAudioEndpointInfo>> EnumerateEndpointsAsync(
        Guid? targetPhoneContainerId = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var defaultCommRenderId = NonEmpty(SafeGetDefaultId(AudioEndpointFlow.Render, AudioDeviceRole.Communications))
            ?? NonEmpty(SafeGetDefaultId(AudioEndpointFlow.Render, AudioDeviceRole.Default));
        var defaultCommCaptureId = NonEmpty(SafeGetDefaultId(AudioEndpointFlow.Capture, AudioDeviceRole.Communications))
            ?? NonEmpty(SafeGetDefaultId(AudioEndpointFlow.Capture, AudioDeviceRole.Default));

        // Query PnP AudioEndpoint nodes (covers both Active and NotPresent/Unplugged Bluetooth HFP endpoints) for ContainerId + Parent + Name
        var pnpPropsByMmId = await LoadAudioPnpMetadataAsync(ct);

        var list = new List<WindowsAudioEndpointInfo>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var enumType = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator, throwOnError: true)!;
            var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
            try
            {
                if (enumerator.EnumAudioEndpoints(2 /* eAll */, DeviceStateMaskAll, out var coll) == 0 && coll is not null)
                {
                    try
                    {
                        if (coll.GetCount(out var count) == 0)
                        {
                            for (uint i = 0; i < count; i++)
                            {
                                ct.ThrowIfCancellationRequested();
                                if (coll.Item(i, out var dev) == 0 && dev is not null)
                                {
                                    try
                                    {
                                        if (ReadEndpointInfo(dev, targetPhoneContainerId, defaultCommRenderId, defaultCommCaptureId, pnpPropsByMmId) is { } info &&
                                            seenIds.Add(info.Id))
                                        {
                                            list.Add(info);
                                        }
                                    }
                                    finally { Marshal.ReleaseComObject(dev); }
                                }
                            }
                        }
                    }
                    finally { Marshal.ReleaseComObject(coll); }
                }

                // Some Windows builds omit DEVICE_STATE_NOTPRESENT (0x4) Bluetooth HFP endpoints from EnumAudioEndpoints;
                // probe matching PnP HFP (0000111f) nodes directly via GetDevice so paired HFP endpoints are reported accurately.
                foreach (var kv in pnpPropsByMmId)
                {
                    ct.ThrowIfCancellationRequested();
                    if (seenIds.Contains(kv.Key)) continue;
                    if (!IsHfpParentId(kv.Value.ParentId)) continue;
                    if (enumerator.GetDevice(kv.Key, out var hfpDev) == 0 && hfpDev is not null)
                    {
                        try
                        {
                            if (ReadEndpointInfo(hfpDev, targetPhoneContainerId, defaultCommRenderId, defaultCommCaptureId, pnpPropsByMmId) is { } info &&
                                seenIds.Add(info.Id))
                            {
                                list.Add(info);
                            }
                        }
                        finally { Marshal.ReleaseComObject(hfpDev); }
                    }
                }
            }
            finally { Marshal.ReleaseComObject(enumerator); }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[CallsHFP] CoreAudio enumeration failed: {ex.GetType().Name}");
        }

        return list;
    }

    private static async Task<Dictionary<string, (Guid? ContainerId, string ParentId, string Enumerator, string Name)>> LoadAudioPnpMetadataAsync(
        CancellationToken ct)
    {
        var map = new Dictionary<string, (Guid?, string, string, string)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            const string audioClassAqs = "System.Devices.ClassGuid:=\"{c166523c-fe0c-4a94-a586-f1a80cfbbf3e}\"";
            string[] props = [PropContainerId, PropParent, PropEnumerator];
            var pnpNodes = await DeviceInformation.FindAllAsync(audioClassAqs, props, DeviceInformationKind.Device).AsTask(ct);
            foreach (var node in pnpNodes)
            {
                // node.Id is "SWD\\MMDEVAPI\\{0.0.0.00000000}.{...}" -> extract "{0.0.x...}.{...}"
                var marker = "MMDEVAPI\\";
                var idx = node.Id.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                var mmId = idx >= 0 ? node.Id[(idx + marker.Length)..] : node.Id;

                Guid? cid = node.Properties.TryGetValue(PropContainerId, out var cObj) && cObj is Guid g && g != Guid.Empty ? g : null;
                var parent = node.Properties.TryGetValue(PropParent, out var pObj) && pObj is string p ? p : string.Empty;
                var enumName = node.Properties.TryGetValue(PropEnumerator, out var eObj) && eObj is string en ? en : string.Empty;
                map[mmId] = (cid, parent, enumName, node.Name ?? string.Empty);
            }
        }
        catch { }
        return map;
    }

    private static WindowsAudioEndpointInfo? ReadEndpointInfo(
        IMMDevice dev,
        Guid? targetPhoneContainerId,
        string? defaultCommRenderId,
        string? defaultCommCaptureId,
        Dictionary<string, (Guid? ContainerId, string ParentId, string Enumerator, string Name)> pnpPropsByMmId)
    {
        if (dev.GetId(out var id) != 0 || string.IsNullOrWhiteSpace(id)) return null;
        if (dev.GetState(out var state) != 0) state = 0;

        var flow = (dev as IMMEndpoint)?.GetDataFlow(out var rawFlow) == 0 && rawFlow == EDataFlowCapture
            ? AudioEndpointFlow.Capture
            : AudioEndpointFlow.Render;

        string name = string.Empty;
        string enumeratorName = string.Empty;
        string parentId = string.Empty;
        Guid? containerId = null;

        if (dev.OpenPropertyStore(StgmRead, out var storePtr) == 0 && storePtr != IntPtr.Zero)
        {
            var store = (IPropertyStore)Marshal.GetObjectForIUnknown(storePtr);
            Marshal.Release(storePtr);
            try
            {
                name = ReadPropString(store, PkeyFriendlyName) ?? string.Empty;
                enumeratorName = ReadPropString(store, PkeyEnumeratorName) ?? string.Empty;
                parentId = ReadPropString(store, PkeyParentId) ?? string.Empty;
                containerId = ReadPropGuid(store, PkeyContainerId);
            }
            finally { Marshal.ReleaseComObject(store); }
        }

        if (pnpPropsByMmId.TryGetValue(id, out var pnp))
        {
            if (string.IsNullOrWhiteSpace(name)) name = pnp.Name;
            containerId ??= pnp.ContainerId;
            if (string.IsNullOrEmpty(parentId)) parentId = pnp.ParentId;
            if (string.IsNullOrEmpty(enumeratorName)) enumeratorName = pnp.Enumerator;
        }

        var isActive = state == DeviceStateActive;
        var isHfpNode = IsHfpParentId(parentId);
        var isPhoneHfp = targetPhoneContainerId.HasValue
            ? (containerId.HasValue && containerId.Value == targetPhoneContainerId.Value && isHfpNode)
            : isHfpNode;

        if (!isHfpNode && (state == 2 /* DISABLED */ || state == 4 /* NOTPRESENT */))
        {
            return null;
        }

        var isDefaultComm = flow == AudioEndpointFlow.Render
            ? string.Equals(id, defaultCommRenderId, StringComparison.OrdinalIgnoreCase)
            : string.Equals(id, defaultCommCaptureId, StringComparison.OrdinalIgnoreCase);

        return new WindowsAudioEndpointInfo(
            id,
            string.IsNullOrWhiteSpace(name) ? id : name,
            flow,
            containerId,
            enumeratorName,
            parentId,
            state != 2,
            isActive,
            isDefaultComm,
            isPhoneHfp);
    }

    private static string? ReadPropString(IPropertyStore store, PropertyKey key)
    {
        var k = key;
        if (store.GetValue(ref k, out var pv) != 0) return null;
        try
        {
            return pv.vt == 31 && pv.ptrVal != IntPtr.Zero ? Marshal.PtrToStringUni(pv.ptrVal) : null;
        }
        finally { PropVariantClear(ref pv); }
    }

    private static Guid? ReadPropGuid(IPropertyStore store, PropertyKey key)
    {
        var k = key;
        if (store.GetValue(ref k, out var pv) != 0) return null;
        try
        {
            if (pv.vt == 72 && pv.ptrVal != IntPtr.Zero)
            {
                var g = Marshal.PtrToStructure<Guid>(pv.ptrVal);
                return g == Guid.Empty ? null : g;
            }
            return null;
        }
        finally { PropVariantClear(ref pv); }
    }

    public async Task<VerifiedCallAudioRoute> ResolveCallRouteAsync(
        Guid? phoneContainerId,
        string? preferredSpeakerId = null,
        string? preferredMicId = null,
        CancellationToken ct = default,
        string? phoneName = null)
    {
        var all = MatchPhoneEndpoints(await EnumerateEndpointsAsync(phoneContainerId, ct), phoneContainerId, phoneName);

        var hfpRender = all.FirstOrDefault(e => e.Flow == AudioEndpointFlow.Render && e.IsBluetoothHfpForPhone);
        var hfpCapture = all.FirstOrDefault(e => e.Flow == AudioEndpointFlow.Capture && e.IsBluetoothHfpForPhone);

        var localRenderCandidates = all.Where(e =>
            e.Flow == AudioEndpointFlow.Render &&
            e.IsActiveCoreAudio &&
            !e.IsBluetoothHfpForPhone).ToList();

        var targetSpeaker = SelectLocalEndpoint(localRenderCandidates, preferredSpeakerId);

        var localCaptureCandidates = all.Where(e =>
            e.Flow == AudioEndpointFlow.Capture &&
            e.IsActiveCoreAudio &&
            !e.IsBluetoothHfpForPhone).ToList();

        var targetMic = SelectLocalEndpoint(localCaptureCandidates, preferredMicId);

        // Check whether a real Bluetooth HFP parent node (0000111f) exists in the matched ContainerId,
        // NOT hardcoded English friendly names. If TargetSpeaker + TargetMic are active and HFP endpoint exists or is active, report honestly.
        var hfpReady = hfpRender is { IsActiveCoreAudio: true } && hfpCapture is { IsActiveCoreAudio: true };
        var hfpEndpointPresent = hfpRender is not null && hfpCapture is not null;

        // Requirement #7: Implement mic mute only when active call route and microphone are verified
        var muteTarget = targetMic is { IsActiveCoreAudio: true }
            ? targetMic
            : (hfpCapture is { IsActiveCoreAudio: true } ? hfpCapture : null);

        var hwMuted = false;
        var canMute = muteTarget is not null && TryGetEndpointMute(muteTarget.Id, out hwMuted);
        var isMuted = _softMuteActive || (canMute && hwMuted);

        var summary = hfpReady
            ? "Call audio ready on this PC"
            : (hfpEndpointPresent
                ? "Bluetooth connected — call audio activates during calls"
                : (phoneContainerId.HasValue
                    ? "Call audio needs one-time setup on this PC"
                    : "Pair your phone over Bluetooth for PC call audio"));

        return new VerifiedCallAudioRoute(
            hfpReady,
            hfpRender,
            hfpCapture,
            targetSpeaker,
            targetMic,
            localRenderCandidates,
            localCaptureCandidates,
            canMute,
            isMuted,
            summary);
    }

    // Bluetooth and CoreAudio can assign separate containers to the same phone.
    // Never combine the speaker of one Bluetooth device with another device's mic.
    public static WindowsAudioEndpointInfo? SelectLocalEndpoint(
        IReadOnlyList<WindowsAudioEndpointInfo> devices, string? preferredId)
    {
        var available = devices.Where(d => d.IsActiveCoreAudio && !d.IsBluetoothHfpForPhone);
        return available.FirstOrDefault(d => string.Equals(d.Id, preferredId, StringComparison.OrdinalIgnoreCase))
            ?? available.FirstOrDefault(d => d.IsDefaultCommunications)
            ?? available.FirstOrDefault();
    }

    public static IReadOnlyList<WindowsAudioEndpointInfo> MatchPhoneEndpoints(
        IReadOnlyList<WindowsAudioEndpointInfo> endpoints, Guid? phoneId, string? phoneName)
    {
        var hfp = endpoints.Where(e => IsHfpParentId(e.ParentDeviceId) && e.ContainerId.HasValue);
        var match = phoneId;
        if (phoneId.HasValue && !hfp.Any(e => e.ContainerId == phoneId) &&
            !string.IsNullOrWhiteSpace(phoneName))
        {
            var name = phoneName.Trim();
            var containers = hfp.Where(e =>
                    e.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                    e.Name.Contains($"({name})", StringComparison.OrdinalIgnoreCase) ||
                    e.Name.Contains($"({name} Hands-Free", StringComparison.OrdinalIgnoreCase))
                .GroupBy(e => e.ContainerId)
                .Where(g => g.Any(e => e.Flow == AudioEndpointFlow.Render) &&
                            g.Any(e => e.Flow == AudioEndpointFlow.Capture))
                .ToArray();
            if (containers.Length == 1) match = containers[0].Key;
        }

        return endpoints.Select(e => e with
        {
            IsBluetoothHfpForPhone = match.HasValue && e.ContainerId == match && IsHfpParentId(e.ParentDeviceId)
        }).ToList();
    }

    public async Task<(string? RenderId, string? CaptureId)> FindHfpEndpointIdsByContainerAsync(
        Guid phoneContainerId, string? phoneName = null, CancellationToken ct = default)
    {
        var route = await ResolveCallRouteAsync(phoneContainerId, ct: ct, phoneName: phoneName);
        return (route.PhoneHfpRenderEndpoint?.Id, route.PhoneHfpCaptureEndpoint?.Id);
    }

    public bool TrySetMicrophoneMute(string? captureEndpointId, bool mute, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(captureEndpointId))
        {
            error = "No verified microphone endpoint is active.";
            return false;
        }

        if (!TryGetEndpointState(captureEndpointId, out var state) || state != DeviceStateActive)
        {
            error = "Selected microphone endpoint is not active.";
            return false;
        }

        if (!TrySetHardwareMute(captureEndpointId, mute))
        {
            error = "Windows audio driver rejected mute change.";
            return false;
        }

        lock (_gate)
        {
            _softMuteActive = mute;
            _nexusMutedEndpointId = mute ? captureEndpointId : null;
        }
        EndpointsChanged?.Invoke();
        return true;
    }

    public bool StartHfpAudioRelay(
        string hfpCaptureId,
        string localSpeakerId,
        string localMicId,
        string hfpRenderId,
        out string? error)
    {
        error = null;
        StopHfpAudioRelay(preserveMute: true);

        if (string.Equals(hfpCaptureId, localMicId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(localSpeakerId, hfpRenderId, StringComparison.OrdinalIgnoreCase))
        {
            error = "Cannot relay an audio endpoint back to itself.";
            return false;
        }

        if (!TryGetEndpointState(hfpCaptureId, out var sc) || sc != DeviceStateActive ||
            !TryGetEndpointState(hfpRenderId, out var sr) || sr != DeviceStateActive ||
            !TryGetEndpointState(localSpeakerId, out var ss) || ss != DeviceStateActive ||
            !TryGetEndpointState(localMicId, out var sm) || sm != DeviceStateActive)
        {
            error = "Required Bluetooth HFP or PC speaker/microphone endpoint is not active.";
            return false;
        }

        try
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    error = "Audio service disposed.";
                    return false;
                }
                _activeRelay = new HfpRelayBridge(
                    hfpCaptureId,
                    localSpeakerId,
                    localMicId,
                    hfpRenderId,
                    () => _softMuteActive,
                    () => EndpointsChanged?.Invoke(),
                    _log);
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public void StopHfpAudioRelay(bool preserveMute = false)
    {
        HfpRelayBridge? relay;
        string? unmuteId;
        lock (_gate)
        {
            relay = _activeRelay;
            _activeRelay = null;
            // Restore the old physical mic when switching devices. The
            // software gate keeps the next uplink muted across the change.
            unmuteId = _nexusMutedEndpointId;
            _nexusMutedEndpointId = null;
            if (!preserveMute)
            {
                _softMuteActive = false;
            }
        }
        relay?.Dispose();
        if (!string.IsNullOrWhiteSpace(unmuteId))
        {
            TrySetHardwareMute(unmuteId, false);
        }
    }

    internal static string? ExtractMmDevApiId(string winrtOrMmId)
    {
        if (string.IsNullOrWhiteSpace(winrtOrMmId)) return null;
        if (winrtOrMmId.StartsWith("{", StringComparison.Ordinal)) return winrtOrMmId;
        var idx = winrtOrMmId.IndexOf("#{", StringComparison.Ordinal);
        if (idx < 0) return winrtOrMmId;
        var tail = winrtOrMmId[(idx + 1)..];
        var hashIdx = tail.IndexOf('#');
        return hashIdx > 0 ? tail[..hashIdx] : tail;
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string? SafeGetDefaultId(AudioEndpointFlow flow, AudioDeviceRole role)
    {
        try
        {
            var winrtId = flow == AudioEndpointFlow.Render
                ? MediaDevice.GetDefaultAudioRenderId(role)
                : MediaDevice.GetDefaultAudioCaptureId(role);
            return ExtractMmDevApiId(winrtId);
        }
        catch
        {
            return null;
        }
    }

    public static bool TryGetEndpointStateDirect(string endpointId, out uint state) =>
        TryGetEndpointState(endpointId, out state);

    private static bool TryGetEndpointState(string endpointId, out uint state)
    {
        state = 0;
        try
        {
            var enumType = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator, throwOnError: true)!;
            var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
            try
            {
                if (enumerator.GetDevice(endpointId, out var dev) != 0 || dev is null) return false;
                try { return dev.GetState(out state) == 0; }
                finally { Marshal.ReleaseComObject(dev); }
            }
            finally { Marshal.ReleaseComObject(enumerator); }
        }
        catch { return false; }
    }

    public static bool TryGetMixFormatSummary(string endpointId, out string summary)
    {
        summary = string.Empty;
        var fmtPtr = IntPtr.Zero;
        try
        {
            var enumType = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator, throwOnError: true)!;
            var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
            try
            {
                if (enumerator.GetDevice(endpointId, out var dev) != 0 || dev is null) return false;
                try
                {
                    var iidClient = IidIAudioClient;
                    if (dev.Activate(ref iidClient, ClsctxAll, IntPtr.Zero, out var clientObj) != 0 || clientObj is null) return false;
                    var client = (IAudioClient2)clientObj;
                    try
                    {
                        ConfigureVoiceStream(client);
                        if (client.GetMixFormat(out fmtPtr) != 0 || fmtPtr == IntPtr.Zero) return false;
                        var formatTag = (ushort)Marshal.ReadInt16(fmtPtr, 0);
                        var channels = (ushort)Marshal.ReadInt16(fmtPtr, 2);
                        var sampleRate = Marshal.ReadInt32(fmtPtr, 4);
                        var blockAlign = (ushort)Marshal.ReadInt16(fmtPtr, 12);
                        var bitsPerSample = (ushort)Marshal.ReadInt16(fmtPtr, 14);
                        var extraSize = (ushort)Marshal.ReadInt16(fmtPtr, 16);
                        var subTag = "n/a";
                        if (formatTag == 0xFFFE && extraSize >= 22)
                        {
                            var subBytes = new byte[16];
                            Marshal.Copy(IntPtr.Add(fmtPtr, 24), subBytes, 0, 16);
                            var subGuid = new Guid(subBytes);
                            subTag = subGuid == KsSubTypeIeeeFloat ? "IEEE_FLOAT" : subGuid.ToString();
                        }
                        summary = $"tag=0x{formatTag:X4} ch={channels} rate={sampleRate}Hz bits={bitsPerSample} align={blockAlign}B sub={subTag}";
                        return true;
                    }
                    finally { Marshal.ReleaseComObject(client); }
                }
                finally { Marshal.ReleaseComObject(dev); }
            }
            finally { Marshal.ReleaseComObject(enumerator); }
        }
        catch { return false; }
        finally
        {
            if (fmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fmtPtr);
        }
    }

    public static bool TryGetEndpointMute(string endpointId, out bool muted) =>
        TryReadEndpointLevel(endpointId, out muted, out _);

    public static bool TryReadEndpointLevel(string endpointId, out bool muted, out float? level)
    {
        muted = false;
        level = null;
        try
        {
            var enumType = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator, throwOnError: true)!;
            var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
            try
            {
                var hrDev = enumerator.GetDevice(endpointId, out var dev);
                if (hrDev != 0 || dev is null) return false;
                try
                {
                    var iid = IidIAudioEndpointVolume;
                    var hrAct = dev.Activate(ref iid, ClsctxAll, IntPtr.Zero, out var volObj);
                    if (hrAct != 0 || volObj is null) return false;
                    var vol = (IAudioEndpointVolume)volObj;
                    try
                    {
                        if (vol.GetMasterVolumeLevelScalar(out var scalar) == 0) level = scalar;
                        var hrMute = vol.GetMute(out muted);
                        return hrMute == 0;
                    }
                    finally { Marshal.ReleaseComObject(vol); }
                }
                finally { Marshal.ReleaseComObject(dev); }
            }
            finally { Marshal.ReleaseComObject(enumerator); }
        }
        catch { return false; }
    }

    private static bool TrySetHardwareMute(string endpointId, bool mute)
    {
        try
        {
            var enumType = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator, throwOnError: true)!;
            var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;
            try
            {
                if (enumerator.GetDevice(endpointId, out var dev) != 0 || dev is null) return false;
                try
                {
                    var iid = IidIAudioEndpointVolume;
                    if (dev.Activate(ref iid, ClsctxAll, IntPtr.Zero, out var volObj) != 0 || volObj is null) return false;
                    var vol = (IAudioEndpointVolume)volObj;
                    try { return vol.SetMute(mute, IntPtr.Zero) == 0; }
                    finally { Marshal.ReleaseComObject(vol); }
                }
                finally { Marshal.ReleaseComObject(dev); }
            }
            finally { Marshal.ReleaseComObject(enumerator); }
        }
        catch { return false; }
    }

    public void Dispose()
    {
        StopHfpAudioRelay();
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            MediaDevice.DefaultAudioRenderDeviceChanged -= OnDefaultRenderChanged;
            MediaDevice.DefaultAudioCaptureDeviceChanged -= OnDefaultCaptureChanged;
            StopWatcher(_renderWatcher, OnEndpointEvent, OnEndpointUpdated);
            StopWatcher(_captureWatcher, OnEndpointEvent, OnEndpointUpdated);
            _renderWatcher = null;
            _captureWatcher = null;
        }
    }

    private static void StopWatcher(
        DeviceWatcher? watcher,
        Windows.Foundation.TypedEventHandler<DeviceWatcher, DeviceInformation> onAdded,
        Windows.Foundation.TypedEventHandler<DeviceWatcher, DeviceInformationUpdate> onUpdated)
    {
        if (watcher is null) return;
        watcher.Added -= onAdded;
        watcher.Updated -= onUpdated;
        watcher.Removed -= onUpdated;
        try
        {
            if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                watcher.Stop();
        }
        catch { }
    }

    public static float MeasureFloatPeak(ReadOnlySpan<byte> packet)
    {
        float peak = 0;
        foreach (var sample in MemoryMarshal.Cast<byte, float>(packet))
        {
            if (float.IsFinite(sample)) peak = Math.Max(peak, Math.Abs(sample));
        }
        return peak;
    }

    private static bool IsFloatMix(IntPtr format)
    {
        if (Marshal.ReadInt16(format, 14) != 32) return false;
        var tag = (ushort)Marshal.ReadInt16(format, 0);
        return tag == 3 || (tag == 0xFFFE && Marshal.ReadInt16(format, 16) >= 22 &&
            Marshal.PtrToStructure<Guid>(format + 24) == KsSubTypeIeeeFloat);
    }

    private static void LogSessionLevel(IAudioClient2 client, string role, Action<string>? log)
    {
        var iid = typeof(ISimpleAudioVolume).GUID;
        if (client.GetService(ref iid, out var service) != 0 || service is null) return;
        try
        {
            if (service is ISimpleAudioVolume volume && volume.GetMute(out var mute) == 0 &&
                volume.GetMasterVolume(out var level) == 0)
                log?.Invoke($"[CallsHFP] {role} session muted={mute != 0}, level={level:P0}");
        }
        finally { Marshal.ReleaseComObject(service); }
    }

    private sealed class HfpRelayBridge : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly Thread _downlinkThread;
        private readonly Thread _uplinkThread;

        private int _startedPipes;
        private long _lastUplink = -1;
        private long _lastDownlink = -1;
        public bool IsPassingAudio => IsStreaming && RelayHealth.HasRecentFrames(
            Volatile.Read(ref _lastUplink), Volatile.Read(ref _lastDownlink), Environment.TickCount64);
        public bool IsAlive => !_cts.IsCancellationRequested && _downlinkThread.IsAlive && _uplinkThread.IsAlive;
        public bool IsStreaming => IsAlive && Volatile.Read(ref _startedPipes) == 2;

        public HfpRelayBridge(
            string hfpCaptureId,
            string localSpeakerId,
            string localMicId,
            string hfpRenderId,
            Func<bool> isMuted,
            Action onStreamStateChanged,
            Action<string>? log)
        {
            _downlinkThread = StartPipe("NexusHfpDownlink", "Downlink(HFP->Spk)", hfpCaptureId, localSpeakerId, null, onStreamStateChanged, log);
            _uplinkThread = StartPipe("NexusHfpUplink", "Uplink(Mic->HFP)", localMicId, hfpRenderId, isMuted, onStreamStateChanged, log);
        }

        private Thread StartPipe(string name, string label, string captureId, string renderId, Func<bool>? muteCheck, Action onStreamStateChanged, Action<string>? log)
        {
            var t = new Thread(() => RunPump(label, captureId, renderId, muteCheck, _cts.Token, onStreamStateChanged, log))
            {
                IsBackground = true,
                Name = name,
                Priority = ThreadPriority.AboveNormal
            };
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
            return t;
        }

        private void RunPump(string label, string captureId, string renderId, Func<bool>? muteCheck, CancellationToken ct, Action onStreamStateChanged, Action<string>? log)
        {
            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? capDev = null;
            IMMDevice? renDev = null;
            IAudioClient2? capClient = null;
            IAudioClient2? renClient = null;
            IAudioCaptureClient? capture = null;
            IAudioRenderClient? render = null;
            var capFmtPtr = IntPtr.Zero;
            var renFmtPtr = IntPtr.Zero;

            try
            {
                var enumType = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator, throwOnError: true)!;
                enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;

                int hrCapGet = enumerator.GetDevice(captureId, out capDev);
                log?.Invoke($"[CallsHFP] Relay {label} cap.GetDevice HR=0x{hrCapGet:X8} id={captureId}");
                Marshal.ThrowExceptionForHR(hrCapGet);

                int hrRenGet = enumerator.GetDevice(renderId, out renDev);
                log?.Invoke($"[CallsHFP] Relay {label} ren.GetDevice HR=0x{hrRenGet:X8} id={renderId}");
                Marshal.ThrowExceptionForHR(hrRenGet);
                if (capDev is null || renDev is null) return;

                if (capDev.GetState(out var capState) == 0)
                    log?.Invoke($"[CallsHFP] Relay {label} cap.State=0x{capState:X}");
                if (renDev.GetState(out var renState) == 0)
                    log?.Invoke($"[CallsHFP] Relay {label} ren.State=0x{renState:X}");

                var iidClient = IidIAudioClient;
                int hrCapAct = capDev.Activate(ref iidClient, ClsctxAll, IntPtr.Zero, out var capObj);
                log?.Invoke($"[CallsHFP] Relay {label} cap.Activate(IAudioClient) HR=0x{hrCapAct:X8}");
                Marshal.ThrowExceptionForHR(hrCapAct);
                if (capObj is null) return;
                capClient = (IAudioClient2)capObj;

                int hrRenAct = renDev.Activate(ref iidClient, ClsctxAll, IntPtr.Zero, out var renObj);
                log?.Invoke($"[CallsHFP] Relay {label} ren.Activate(IAudioClient) HR=0x{hrRenAct:X8}");
                Marshal.ThrowExceptionForHR(hrRenAct);
                if (renObj is null) return;
                renClient = (IAudioClient2)renObj;
                ConfigureVoiceStream(capClient);
                ConfigureVoiceStream(renClient);

                int hrCapFmt = capClient.GetMixFormat(out capFmtPtr);
                log?.Invoke($"[CallsHFP] Relay {label} cap.GetMixFormat HR=0x{hrCapFmt:X8}");
                Marshal.ThrowExceptionForHR(hrCapFmt);

                // Ask the microphone capture client for the phone's mono mix. The
                // Bluetooth renderer then receives its native sample rate and layout.
                const uint convert = StreamFlagAutoConvert | StreamFlagSrcQuality;
                var uplink = muteCheck is not null;
                var nativeOutput = uplink && renClient.GetMixFormat(out renFmtPtr) == 0 &&
                    renFmtPtr != IntPtr.Zero && Marshal.ReadInt16(renFmtPtr, 2) == 1;
                var wireFormat = nativeOutput ? renFmtPtr : capFmtPtr;
                int hrCapInit = capClient.Initialize(SharedMode, nativeOutput ? convert : 0, 400_000, 0, wireFormat, IntPtr.Zero);
                if (hrCapInit < 0 && nativeOutput)
                {
                    log?.Invoke($"[CallsHFP] Capture conversion unavailable (0x{hrCapInit:X8}), using render conversion.");
                    nativeOutput = false;
                    wireFormat = capFmtPtr;
                    hrCapInit = capClient.Initialize(SharedMode, 0, 400_000, 0, wireFormat, IntPtr.Zero);
                }
                log?.Invoke($"[CallsHFP] Relay {label} cap.Initialize HR=0x{hrCapInit:X8}");
                Marshal.ThrowExceptionForHR(hrCapInit);

                int hrRenInit = renClient.Initialize(SharedMode, nativeOutput ? 0 : convert, 400_000, 0, wireFormat, IntPtr.Zero);
                log?.Invoke($"[CallsHFP] Relay {label} ren.Initialize HR=0x{hrRenInit:X8}");
                Marshal.ThrowExceptionForHR(hrRenInit);
                if (uplink)
                {
                    LogSessionLevel(capClient, "Microphone", log);
                    LogSessionLevel(renClient, "Bluetooth output", log);
                }

                var iidCap = IidIAudioCaptureClient;
                int hrCapSvc = capClient.GetService(ref iidCap, out var ccObj);
                log?.Invoke($"[CallsHFP] Relay {label} cap.GetService HR=0x{hrCapSvc:X8}");
                Marshal.ThrowExceptionForHR(hrCapSvc);
                if (ccObj is null) return;
                capture = (IAudioCaptureClient)ccObj;

                var iidRen = IidIAudioRenderClient;
                int hrRenSvc = renClient.GetService(ref iidRen, out var rcObj);
                log?.Invoke($"[CallsHFP] Relay {label} ren.GetService HR=0x{hrRenSvc:X8}");
                Marshal.ThrowExceptionForHR(hrRenSvc);
                if (rcObj is null) return;
                render = (IAudioRenderClient)rcObj;

                Marshal.ThrowExceptionForHR(renClient.GetBufferSize(out var renBufferFrames));

                // Prime playback before Start so the Bluetooth renderer isn't starved
                // while the capture endpoint waits for its first packet.
                Marshal.ThrowExceptionForHR(render.GetBuffer(renBufferFrames, out _));
                Marshal.ThrowExceptionForHR(render.ReleaseBuffer(renBufferFrames, BufferFlagSilent));

                int hrCapStart = capClient.Start();
                log?.Invoke($"[CallsHFP] Relay {label} cap.Start HR=0x{hrCapStart:X8}");
                Marshal.ThrowExceptionForHR(hrCapStart);

                int hrRenStart = renClient.Start();
                log?.Invoke($"[CallsHFP] Relay {label} ren.Start HR=0x{hrRenStart:X8}");
                Marshal.ThrowExceptionForHR(hrRenStart);

                log?.Invoke($"[CallsHFP] Relay {label} clients started.");
                if (Interlocked.Increment(ref _startedPipes) == 2) onStreamStateChanged();

                var bytesPerFrame = ReadBlockAlign(wireFormat);
                var measureMic = uplink && IsFloatMix(wireFormat);
                float peak = 0;
                if (uplink)
                    log?.Invoke($"[CallsHFP] Mic output: native={nativeOutput}, channels={Marshal.ReadInt16(wireFormat, 2)}, rate={Marshal.ReadInt32(wireFormat, 4)}");
                var transferBuf = new byte[Math.Max(4096, (int)(bytesPerFrame * 4096))];
                var zeroBuf = new byte[transferBuf.Length];
                long written = 0;
                long silent = 0;
                var stats = System.Diagnostics.Stopwatch.StartNew();
                while (!ct.IsCancellationRequested)
                {
                    if (stats.ElapsedMilliseconds >= 3000)
                    {
                        var signal = measureMic ? $", mic signal={peak > 0.001f}" : "";
                        log?.Invoke($"[CallsHFP] {label} frames written={written}, flagged silent={silent}{signal}");
                        peak = 0;
                        written = silent = 0;
                        stats.Restart();
                    }
                    Marshal.ThrowExceptionForHR(capture.GetNextPacketSize(out var packetFrames));
                    if (packetFrames == 0)
                    {
                        Thread.Sleep(5);
                        continue;
                    }
                    while (packetFrames > 0 && !ct.IsCancellationRequested)
                    {
                        Marshal.ThrowExceptionForHR(capture.GetBuffer(out var srcPtr, out var numFrames, out var flags, out _, out _));
                        try
                        {
                            Marshal.ThrowExceptionForHR(renClient.GetCurrentPadding(out var padding));
                            if (numFrames > 0 && renBufferFrames > padding)
                            {
                                var writable = Math.Min(numFrames, renBufferFrames - padding);
                                if (writable > 0)
                                {
                                    Marshal.ThrowExceptionForHR(render.GetBuffer(writable, out var dstPtr));
                                    var totalBytes = (int)(writable * bytesPerFrame);
                                    if (totalBytes > transferBuf.Length)
                                    {
                                        transferBuf = new byte[totalBytes];
                                        zeroBuf = new byte[totalBytes];
                                    }
                                    if (muteCheck?.Invoke() == true || (flags & BufferFlagSilent) != 0)
                                    {
                                        silent += writable;
                                        Marshal.Copy(zeroBuf, 0, dstPtr, totalBytes);
                                    }
                                    else
                                    {
                                        Marshal.Copy(srcPtr, transferBuf, 0, totalBytes);
                                        if (measureMic)
                                            peak = Math.Max(peak, MeasureFloatPeak(transferBuf.AsSpan(0, totalBytes)));
                                        Marshal.Copy(transferBuf, 0, dstPtr, totalBytes);
                                    }
                                    Marshal.ThrowExceptionForHR(render.ReleaseBuffer(writable, 0));
                                    if (uplink) Volatile.Write(ref _lastUplink, Environment.TickCount64);
                                    else Volatile.Write(ref _lastDownlink, Environment.TickCount64);
                                    written += writable;
                                }
                            }
                        }
                        finally { Marshal.ThrowExceptionForHR(capture.ReleaseBuffer(numFrames)); }

                        Marshal.ThrowExceptionForHR(capture.GetNextPacketSize(out packetFrames));
                    }
                }
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                log?.Invoke($"[CallsHFP] Relay {label} stopped: {ex.GetType().Name} (HR=0x{ex.HResult:X8}): {ex.Message}");
            }
            finally
            {
                if (capFmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(capFmtPtr);
                if (renFmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(renFmtPtr);
                if (capture is not null) Marshal.ReleaseComObject(capture);
                if (render is not null) Marshal.ReleaseComObject(render);
                if (capClient is not null) { try { capClient.Stop(); } catch { } Marshal.ReleaseComObject(capClient); }
                if (renClient is not null) { try { renClient.Stop(); } catch { } Marshal.ReleaseComObject(renClient); }
                if (capDev is not null) Marshal.ReleaseComObject(capDev);
                if (renDev is not null) Marshal.ReleaseComObject(renDev);
                if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
                if (!ct.IsCancellationRequested)
                {
                    try { onStreamStateChanged(); } catch { }
                }
            }
        }

        private static uint ReadBlockAlign(IntPtr fmtPtr) =>
            (uint)Math.Max((short)2, Marshal.ReadInt16(fmtPtr, 12));

        public void Dispose()
        {
            _cts.Cancel();
            _downlinkThread.Join(500);
            _uplinkThread.Join(500);
            _cts.Dispose();
        }
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PropertyKey
    {
        public readonly Guid fmtid;
        public readonly uint pid;
        public PropertyKey(Guid fmtid, uint pid) { this.fmtid = fmtid; this.pid = pid; }
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr ptrVal;
        [FieldOffset(8)] public uint uintVal;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PropertyKey pkey);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant pv);
    }

    [ComImport, Guid("1BE09788-6894-4089-8586-9A2A6C265AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMEndpoint
    {
        [PreserveSig] int GetDataFlow(out int pDataFlow);
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection? ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice? ppDevice);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice? ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);
        [PreserveSig] int OpenPropertyStore(int stgmAccess, out IntPtr ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        [PreserveSig] int GetState(out uint pdwState);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int GetChannelCount(out uint pnChannelCount);
        [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, IntPtr pguidEventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, IntPtr pguidEventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
        [PreserveSig] int SetChannelVolumeLevel(uint nChannel, float fLevelDB, IntPtr pguidEventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, IntPtr pguidEventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, IntPtr pguidEventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientProperties
    {
        public uint Size;
        public int Offload;
        public int Category;
        public uint Options;
    }

    private static void ConfigureVoiceStream(IAudioClient2 client)
    {
        var properties = new AudioClientProperties
        {
            Size = (uint)Marshal.SizeOf<AudioClientProperties>(),
            Category = 3 // AudioCategory_Communications
        };
        Marshal.ThrowExceptionForHR(client.SetClientProperties(ref properties));
    }

    // IAudioClient2 includes the IAudioClient slots before its additional methods.
    [ComImport, Guid("726778CD-F60A-4EDA-82DE-E47610CD78AA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient2
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);
        [PreserveSig] int IsOffloadCapable(int category, out int capable);
        [PreserveSig] int SetClientProperties(ref AudioClientProperties properties);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, IntPtr context);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute(int mute, IntPtr context);
        [PreserveSig] int GetMute(out int mute);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint numFramesRequested, out IntPtr ppData);
        [PreserveSig] int ReleaseBuffer(uint numFramesWritten, uint dwFlags);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }
}
