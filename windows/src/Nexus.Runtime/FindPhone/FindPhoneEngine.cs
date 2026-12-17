using System.Text;
using System.Text.Json;
using Nexus.Core.Protocol;

namespace Nexus.Runtime.FindPhone;

public sealed record DeviceFindPhoneState(
    string DeviceId,
    bool IsSupported,
    bool EnabledForHost,
    bool IsRinging,
    int RemainingSeconds,
    bool IsBusy,
    string StatusMessage);

public sealed class FindPhoneEngine : IDisposable
{
    private readonly Func<string, string, string, bool> _sendRawEnvelope;
    private readonly Action<string>? _log;
    private readonly object _lock = new();
    private readonly Dictionary<string, DeviceState> _devices = new(StringComparer.Ordinal);
    private bool _disposed;

    public event Action? StateChanged;

    private sealed class DeviceState
    {
        public string SessionId { get; set; } = string.Empty;
        public bool IsSupported { get; set; }
        public bool EnabledForHost { get; set; } = true;
        public bool IsRinging { get; set; }
        public int RemainingSeconds { get; set; }
        public bool IsBusy { get; set; }
        public long LastSequence { get; set; }
        public string StatusMessage { get; set; } = "Ready";
    }

    public FindPhoneEngine(
        Func<string, string, string, bool> sendRawEnvelope,
        Action<string>? log = null)
    {
        _sendRawEnvelope = sendRawEnvelope;
        _log = log;
    }

    public void OnDeviceSessionConnected(string deviceId, string sessionId, IReadOnlyList<string> peerCapabilities)
    {
        var supported = peerCapabilities.Contains(Capabilities.DeviceFindV1, StringComparer.Ordinal);
        lock (_lock)
        {
            if (_disposed) return;
            _devices[deviceId] = new DeviceState
            {
                SessionId = sessionId,
                IsSupported = supported,
                EnabledForHost = true,
                StatusMessage = supported ? "Ready" : "Update Nexus on phone for Find My Phone"
            };
        }
        RaiseChanged();
    }

    public void OnDeviceDisconnected(string deviceId)
    {
        lock (_lock)
        {
            if (!_devices.Remove(deviceId)) return;
        }
        RaiseChanged();
    }

    public void RevokePeer(string deviceId) => OnDeviceDisconnected(deviceId);

    public DeviceFindPhoneState GetSnapshot(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return new DeviceFindPhoneState(string.Empty, false, false, false, 0, false, "No phone connected");
        }
        lock (_lock)
        {
            if (!_devices.TryGetValue(deviceId, out var st))
            {
                return new DeviceFindPhoneState(deviceId, false, false, false, 0, false, "Phone offline");
            }
            return new DeviceFindPhoneState(
                deviceId, st.IsSupported, st.EnabledForHost, st.IsRinging, st.RemainingSeconds, st.IsBusy, st.StatusMessage);
        }
    }

    public (bool Sent, string Message) RingOrStop(
        string deviceId,
        bool startRinging,
        int durationSeconds = 60,
        bool flashTorch = false)
    {
        string sessionId;
        lock (_lock)
        {
            if (_disposed || !_devices.TryGetValue(deviceId, out var st))
            {
                return (false, "Connect your phone first.");
            }
            if (!st.IsSupported)
            {
                return (false, "Phone does not support Find My Phone yet.");
            }
            if (!st.EnabledForHost)
            {
                return (false, "Disabled in Android Nexus settings for this PC.");
            }
            sessionId = st.SessionId;
            st.IsBusy = true;
            st.StatusMessage = startRinging ? "Sending ring signal..." : "Stopping alarm...";
        }
        RaiseChanged();

        var action = startRinging ? FindPhoneActions.Ring : FindPhoneActions.Stop;
        var payload = new FindPhoneCommandPayload(
            SessionId: sessionId,
            Action: action,
            DurationSeconds: Math.Clamp(durationSeconds, FindPhoneProtocolBounds.MinDurationSeconds, FindPhoneProtocolBounds.MaxDurationSeconds),
            FlashTorch: flashTorch,
            CommandId: Guid.NewGuid().ToString("N"));

        var env = new ProtocolEnvelope(
            V: 1,
            Type: MessageTypes.DeviceFindCommand,
            Id: Guid.NewGuid().ToString(),
            TimestampUtc: DateTimeOffset.UtcNow,
            Payload: JsonSerializer.SerializeToElement(payload, ProtocolJson.Options));

        var rawJson = JsonSerializer.Serialize(env, ProtocolJson.Options);
        var sent = Encoding.UTF8.GetByteCount(rawJson) <= FindPhoneProtocolBounds.MaxEnvelopeBytes &&
                   _sendRawEnvelope(deviceId, sessionId, rawJson);

        lock (_lock)
        {
            if (_devices.TryGetValue(deviceId, out var st) && st.SessionId == sessionId)
            {
                st.IsBusy = false;
                if (!sent)
                {
                    st.StatusMessage = "Could not reach phone.";
                }
            }
        }
        RaiseChanged();
        return sent
            ? (true, startRinging ? "Ring signal sent." : "Stop signal sent.")
            : (false, "Failed to send command to phone.");
    }

    public void HandleIncomingControlMessage(
        string deviceId,
        string sessionId,
        string messageType,
        string? envelopeId,
        string? replyTo,
        JsonElement? payload,
        int serializedEnvelopeBytes)
    {
        switch (messageType)
        {
            case MessageTypes.DeviceFindStatus:
            {
                FindPhoneStatusPayload? status;
                try { status = payload?.Deserialize<FindPhoneStatusPayload>(ProtocolJson.Options); }
                catch { return; }

                if (!FindPhoneProtocolValidator.ValidateStatus(status, serializedEnvelopeBytes).IsValid || status is null)
                {
                    return;
                }

                lock (_lock)
                {
                    if (!_devices.TryGetValue(deviceId, out var st) || st.SessionId != sessionId) return;
                    if (status.SequenceNumber <= st.LastSequence) return;
                    st.LastSequence = status.SequenceNumber;
                    st.EnabledForHost = status.EnabledForHost;
                    st.IsRinging = status.State == FindPhoneStates.Ringing;
                    st.RemainingSeconds = status.RemainingSeconds;
                    st.IsBusy = false;
                    st.StatusMessage = status.State switch
                    {
                        FindPhoneStates.Disabled => "Disabled in phone settings for this PC",
                        FindPhoneStates.Ringing => $"Ringing ({status.RemainingSeconds}s left)",
                        _ => "Ready"
                    };
                }
                RaiseChanged();
                break;
            }

            case MessageTypes.DeviceFindCommandAck:
            {
                FindPhoneCommandAckPayload? ack;
                try { ack = payload?.Deserialize<FindPhoneCommandAckPayload>(ProtocolJson.Options); }
                catch { return; }

                if (!FindPhoneProtocolValidator.ValidateCommandAck(ack, serializedEnvelopeBytes).IsValid || ack is null)
                {
                    return;
                }

                lock (_lock)
                {
                    if (!_devices.TryGetValue(deviceId, out var st) || st.SessionId != sessionId) return;
                    st.IsBusy = false;
                    st.IsRinging = ack.IsRinging;
                    if (ack.Status == FindPhoneAckStatuses.Disabled)
                    {
                        st.EnabledForHost = false;
                    }
                    st.StatusMessage = !string.IsNullOrWhiteSpace(ack.Detail)
                        ? ack.Detail!
                        : (ack.IsRinging ? "Ringing" : "Ready");
                }
                _log?.Invoke($"[FindPhone] {ack.Action} -> {ack.Status} ({ack.Detail})");
                RaiseChanged();
                break;
            }
        }
    }

    private void RaiseChanged()
    {
        try { StateChanged?.Invoke(); } catch { }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _devices.Clear();
        }
    }
}
