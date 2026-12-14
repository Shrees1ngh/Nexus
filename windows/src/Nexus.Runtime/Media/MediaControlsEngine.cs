using System.Text.Json;
using Nexus.Core.Protocol;

namespace Nexus.Runtime.Media;

public sealed record CachedMediaArtwork(
    string SessionKey,
    string ArtworkHash,
    string MimeType,
    int Width,
    int Height,
    byte[] EncodedBytes);

public sealed record MediaCommandFeedback(
    string EnvelopeId,
    string Command,
    string Status,
    string Message,
    bool IsError,
    DateTimeOffset OccurredAtUtc);

public sealed record DeviceMediaState(
    string DeviceId,
    bool IsConnected,
    bool SupportedByPeer,
    bool WindowsEnabled,
    bool WindowsLocalDisplayPaused,
    bool HideMediaMetadata,
    MediaStatusPayload? RemoteStatus,
    MediaStatePayload? LatestState,
    string? SelectedSessionKey,
    IReadOnlyDictionary<string, CachedMediaArtwork> ArtworkBySessionKey,
    int PendingCommandCount,
    MediaCommandFeedback? LastCommandFeedback);

/// <summary>
/// Ephemeral (RAM-only) Windows controller engine for <c>media.controls.v1</c>.
/// Tracks peer-isolated active phone media sessions, local session selection, SHA-256 verified
/// encoded artwork ownership/staging, 5-second command ack deadlines, and privacy purges.
/// </summary>
public sealed class MediaControlsEngine : IDisposable
{
    public static readonly TimeSpan InboundRateWindow = TimeSpan.FromSeconds(10);
    public const int MaxInboundFramesPerWindow = 30;
    public static readonly TimeSpan OutboundCommandWindow = TimeSpan.FromSeconds(5);
    public const int MaxOutboundCommandsPerWindow = 20;
    public const int MaxPendingCommandsPerDevice = 8;
    public static readonly TimeSpan CommandAckTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ManualRefreshCooldown = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan PendingArtworkTtl = TimeSpan.FromSeconds(3);
    public const int MaxCachedArtworkEntriesPerDevice = 16;
    public const int MaxPendingArtworkEntriesPerDevice = 4;
    public const int MaxPendingArtworkBytesPerDevice = 32 * 1024;
    public const int MaxDestroyedSessionTombstones = 64;

    private sealed record StagedArtwork(
        string SessionKey,
        string ArtworkHash,
        string MimeType,
        int Width,
        int Height,
        byte[] EncodedBytes,
        DateTimeOffset StagedAtUtc);

    private sealed record PendingCommandEntry(
        string EnvelopeId,
        string SessionId,
        string SessionKey,
        string Command,
        DateTimeOffset SentAtUtc,
        DateTimeOffset DeadlineUtc);

    private sealed class PeerEntry
    {
        public string SessionId;
        public bool Supported;
        public bool IsConnected;
        public long LastSequence;
        public MediaStatusPayload? RemoteStatus;
        public MediaStatePayload? LatestState;
        public string? SelectedSessionKey;
        public readonly Dictionary<string, MediaSessionItem> KnownSessions = new(StringComparer.Ordinal);
        public readonly Queue<string> DestroyedSessionOrder = new();
        public readonly HashSet<string> DestroyedSessionKeys = new(StringComparer.Ordinal);
        public readonly Dictionary<string, CachedMediaArtwork> SessionArtworkCache = new(StringComparer.Ordinal);
        public readonly LinkedList<string> ArtworkLruOrder = new();
        public readonly Dictionary<string, StagedArtwork> PendingArtwork = new(StringComparer.Ordinal);
        public readonly Dictionary<string, PendingCommandEntry> PendingCommands = new(StringComparer.Ordinal);
        public readonly Queue<DateTimeOffset> InboundRateTimestamps = new();
        public readonly Queue<DateTimeOffset> OutboundCommandTimestamps = new();
        public DateTimeOffset? LastRefreshRequestedAtUtc;
        public MediaCommandFeedback? LastCommandFeedback;

        public PeerEntry(string sessionId, bool supported)
        {
            SessionId = sessionId;
            Supported = supported;
        }
    }

    private readonly Func<string, string, string, bool> _sendRawEnvelope;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly Dictionary<string, PeerEntry> _peers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _enabledDevices = new(StringComparer.Ordinal);
    private readonly Timer? _timeoutSweepTimer;
    private bool _windowsLocalDisplayPaused;
    private bool _hideMediaMetadata;
    private bool _disposed;

    public event Action? MediaStateChanged;

    public MediaControlsEngine(
        Func<string, string, string, bool> sendRawEnvelope,
        Func<DateTimeOffset>? utcNow = null,
        Action<string>? log = null,
        bool enableBackgroundTimeoutTimer = true)
    {
        _sendRawEnvelope = sendRawEnvelope ?? throw new ArgumentNullException(nameof(sendRawEnvelope));
        _now = utcNow ?? (() => DateTimeOffset.UtcNow);
        _log = log;
        if (enableBackgroundTimeoutTimer)
        {
            _timeoutSweepTimer = new Timer(_ => SweepExpiredPendingCommands(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }
    }

    public bool IsMediaControlsEnabledForDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        lock (_gate) return _enabledDevices.Contains(deviceId);
    }

    public bool IsWindowsLocalDisplayPaused
    {
        get { lock (_gate) return _windowsLocalDisplayPaused; }
    }

    public bool HideMediaMetadata
    {
        get { lock (_gate) return _hideMediaMetadata; }
    }

    public IReadOnlyDictionary<string, DeviceMediaState> GetSnapshots()
    {
        lock (_gate)
        {
            var result = new Dictionary<string, DeviceMediaState>(_peers.Count, StringComparer.Ordinal);
            foreach (var (deviceId, entry) in _peers)
            {
                result[deviceId] = BuildStateLocked(deviceId, entry);
            }
            return result;
        }
    }

    public DeviceMediaState? GetSnapshot(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        lock (_gate)
        {
            return _peers.TryGetValue(deviceId, out var entry)
                ? BuildStateLocked(deviceId, entry)
                : null;
        }
    }

    public void SetMediaControlsEnabledForDevice(string deviceId, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;

        string? refreshSessionId = null;
        string? refreshJson = null;
        var changed = false;

        lock (_gate)
        {
            changed = enabled ? _enabledDevices.Add(deviceId) : _enabledDevices.Remove(deviceId);
            if (_peers.TryGetValue(deviceId, out var entry))
            {
                if (!enabled)
                {
                    changed |= ClearMediaCachesAndPendingLocked(entry);
                    entry.LastCommandFeedback = null;
                }
                else if (entry.IsConnected && entry.Supported && !_windowsLocalDisplayPaused)
                {
                    refreshSessionId = entry.SessionId;
                    refreshJson = BuildRequestJson(MediaRequestReasons.UserEnabled);
                }
            }
        }

        if (refreshSessionId is not null && refreshJson is not null)
        {
            _sendRawEnvelope(deviceId, refreshSessionId, refreshJson);
        }

        if (changed) RaiseChangedSafely();
    }

    public void SetWindowsLocalDisplayPaused(bool paused)
    {
        var requestsToSend = new List<(string DeviceId, string SessionId, string RawJson)>();
        var changed = false;

        lock (_gate)
        {
            if (_windowsLocalDisplayPaused == paused) return;
            _windowsLocalDisplayPaused = paused;
            changed = true;

            foreach (var (deviceId, entry) in _peers)
            {
                if (paused)
                {
                    ClearMediaCachesAndPendingLocked(entry);
                    entry.LastCommandFeedback = null;
                }
                else if (entry.IsConnected &&
                         entry.Supported &&
                         _enabledDevices.Contains(deviceId) &&
                         entry.RemoteStatus?.SharingStatus is null or MediaSharingStatuses.Enabled)
                {
                    var json = BuildRequestJson(MediaRequestReasons.ManualRefresh);
                    if (json is not null)
                    {
                        requestsToSend.Add((deviceId, entry.SessionId, json));
                    }
                }
            }
        }

        foreach (var (devId, sessId, rawJson) in requestsToSend)
        {
            _sendRawEnvelope(devId, sessId, rawJson);
        }

        if (changed) RaiseChangedSafely();
    }

    public void SetHideMediaMetadata(bool hide)
    {
        var requestsToSend = new List<(string DeviceId, string SessionId, string RawJson)>();
        var changed = false;

        lock (_gate)
        {
            if (_hideMediaMetadata == hide) return;
            _hideMediaMetadata = hide;
            changed = true;

            foreach (var (deviceId, entry) in _peers)
            {
                if (hide)
                {
                    // Never retain hidden metadata or artwork in RAM.
                    entry.SessionArtworkCache.Clear();
                    entry.ArtworkLruOrder.Clear();
                    entry.PendingArtwork.Clear();

                    if (entry.KnownSessions.Count > 0)
                    {
                        var sanitized = new List<MediaSessionItem>(entry.KnownSessions.Count);
                        foreach (var kv in entry.KnownSessions.ToList())
                        {
                            var stripped = StripMetadata(kv.Value);
                            entry.KnownSessions[kv.Key] = stripped;
                            sanitized.Add(stripped);
                        }
                        if (entry.LatestState is not null)
                        {
                            entry.LatestState = entry.LatestState with { Sessions = sanitized };
                        }
                    }
                }
                else if (entry.IsConnected &&
                         entry.Supported &&
                         !_windowsLocalDisplayPaused &&
                         _enabledDevices.Contains(deviceId) &&
                         entry.RemoteStatus?.SharingStatus is null or MediaSharingStatuses.Enabled &&
                         entry.RemoteStatus?.MetadataRedacted != true)
                {
                    var json = BuildRequestJson(MediaRequestReasons.ManualRefresh);
                    if (json is not null)
                    {
                        requestsToSend.Add((deviceId, entry.SessionId, json));
                    }
                }
            }
        }

        foreach (var (devId, sessId, rawJson) in requestsToSend)
        {
            _sendRawEnvelope(devId, sessId, rawJson);
        }

        if (changed) RaiseChangedSafely();
    }

    public void OnPeerConnected(string deviceId, IReadOnlyList<string> peerCapabilities, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(sessionId)) return;
        var supported = peerCapabilities.Contains(Capabilities.MediaControlsV1, StringComparer.Ordinal);

        lock (_gate)
        {
            if (!_peers.TryGetValue(deviceId, out var entry))
            {
                entry = new PeerEntry(sessionId, supported) { IsConnected = true };
                _peers[deviceId] = entry;
            }
            else if (!string.Equals(entry.SessionId, sessionId, StringComparison.Ordinal))
            {
                entry.SessionId = sessionId;
                entry.Supported = supported;
                entry.LastSequence = 0;
                entry.IsConnected = true;
                entry.RemoteStatus = null;
                entry.InboundRateTimestamps.Clear();
                entry.OutboundCommandTimestamps.Clear();
                entry.LastRefreshRequestedAtUtc = null;
                entry.LastCommandFeedback = null;
                ClearMediaCachesAndPendingLocked(entry);
                entry.DestroyedSessionOrder.Clear();
                entry.DestroyedSessionKeys.Clear();
            }
            else
            {
                entry.Supported = supported;
                entry.IsConnected = true;
            }
        }

        RaiseChangedSafely();
    }

    public void OnPeerDisconnected(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;

        var changed = false;
        lock (_gate)
        {
            if (_peers.TryGetValue(deviceId, out var entry))
            {
                entry.IsConnected = false;
                entry.RemoteStatus = null;
                entry.LastCommandFeedback = null;
                changed |= ClearMediaCachesAndPendingLocked(entry);
                entry.DestroyedSessionOrder.Clear();
                entry.DestroyedSessionKeys.Clear();
                changed = true;
            }
        }

        if (changed) RaiseChangedSafely();
    }

    public void RevokePeer(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;

        var changed = false;
        lock (_gate)
        {
            changed |= _enabledDevices.Remove(deviceId);
            if (_peers.Remove(deviceId, out var entry))
            {
                ClearMediaCachesAndPendingLocked(entry);
                changed = true;
            }
        }

        if (changed) RaiseChangedSafely();
    }

    public bool SelectLocalSession(string deviceId, string? sessionKey)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(sessionKey)) return false;

        var changed = false;
        lock (_gate)
        {
            if (!_peers.TryGetValue(deviceId, out var entry) ||
                !entry.IsConnected ||
                !_enabledDevices.Contains(deviceId) ||
                _windowsLocalDisplayPaused ||
                !entry.KnownSessions.ContainsKey(sessionKey))
            {
                return false;
            }

            if (!string.Equals(entry.SelectedSessionKey, sessionKey, StringComparison.Ordinal))
            {
                entry.SelectedSessionKey = sessionKey;
                changed = true;
            }
        }

        if (changed) RaiseChangedSafely();
        return true;
    }

    public (bool Sent, string? ErrorMessage) SendCommand(
        string deviceId,
        string sessionKey,
        string command,
        long? positionMs = null,
        long? deltaMs = null)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return (false, "No device selected.");

        var envId = Guid.NewGuid().ToString("N");
        var payload = new MediaCommandPayload(sessionKey, command, positionMs, deltaMs);
        var check = MediaControlsProtocolValidator.ValidateCommand(payload, envId);
        if (!check.IsValid) return (false, check.ErrorMessage ?? "Invalid media command.");

        string? sessionId = null;
        string? rawJson = null;
        var now = _now();

        lock (_gate)
        {
            if (!_peers.TryGetValue(deviceId, out var entry) || !entry.IsConnected)
            {
                return (false, "Connect to your paired device to control media.");
            }
            if (!entry.Supported)
            {
                return (false, "Connected phone does not support media controls.");
            }
            if (!_enabledDevices.Contains(deviceId))
            {
                return (false, "Media controls are turned off for this phone on Windows.");
            }
            if (_windowsLocalDisplayPaused)
            {
                return (false, "Media display is paused on this PC.");
            }
            if (entry.RemoteStatus is { } status &&
                !string.Equals(status.SharingStatus, MediaSharingStatuses.Enabled, StringComparison.Ordinal))
            {
                return (false, DescribeUnavailableStatus(status.SharingStatus));
            }
            if (!entry.KnownSessions.TryGetValue(sessionKey, out var activeItem))
            {
                return (false, "Media session is no longer active.");
            }
            if (activeItem.SupportedCommands is not null &&
                !activeItem.SupportedCommands.Contains(command, StringComparer.Ordinal))
            {
                return (false, "This player does not support that control.");
            }

            SweepExpiredPendingCommandsLocked(deviceId, entry, now);
            if (entry.PendingCommands.Count >= MaxPendingCommandsPerDevice)
            {
                entry.LastCommandFeedback = new MediaCommandFeedback(
                    envId, command, MediaCommandAckStatuses.RateLimited,
                    "Too many pending media requests; wait a moment.", true, now);
                return (false, entry.LastCommandFeedback.Message);
            }

            if (!TryConsumeWindowLocked(entry.OutboundCommandTimestamps, MaxOutboundCommandsPerWindow, OutboundCommandWindow, now))
            {
                return (false, "Slow down media commands slightly.");
            }

            var env = new ProtocolEnvelope(
                V: ProtocolNegotiator.CurrentProtocolVersion,
                Type: MessageTypes.MediaCommand,
                Id: envId,
                TimestampUtc: now,
                Payload: JsonSerializer.SerializeToElement(payload, ProtocolJson.Options));
            var serialized = ProtocolEnvelopeSerializer.SerializeAndValidate(env, MediaControlsProtocolBounds.MaxEnvelopeBytes);
            if (!serialized.IsValid || serialized.RawJson is null)
            {
                return (false, serialized.ErrorMessage ?? "Media command exceeds envelope size.");
            }

            sessionId = entry.SessionId;
            rawJson = serialized.RawJson;
            entry.PendingCommands[envId] = new PendingCommandEntry(
                envId,
                sessionId,
                sessionKey,
                command,
                now,
                now.Add(CommandAckTimeout));
        }

        var sent = _sendRawEnvelope(deviceId, sessionId, rawJson);
        if (!sent)
        {
            lock (_gate)
            {
                if (_peers.TryGetValue(deviceId, out var entry) && entry.SessionId == sessionId)
                {
                    entry.PendingCommands.Remove(envId);
                    entry.LastCommandFeedback = new MediaCommandFeedback(
                        envId, command, MediaCommandAckStatuses.Failed,
                        "Could not send media command to phone.", true, _now());
                }
            }
            RaiseChangedSafely();
            return (false, "Could not send media command to phone.");
        }

        RaiseChangedSafely();
        return (true, null);
    }

    public (bool Sent, string? Message) RequestRefresh(
        string deviceId,
        string reason = MediaRequestReasons.ManualRefresh)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return (false, "No device selected.");
        if (string.Equals(reason, MediaRequestReasons.ArtworkMissing, StringComparison.Ordinal))
        {
            return (false, "Invalid refresh reason.");
        }

        string? sessionId = null;
        string? rawJson = null;
        var now = _now();

        lock (_gate)
        {
            if (!_peers.TryGetValue(deviceId, out var entry) || !entry.IsConnected)
            {
                return (false, "Connect to your paired device to refresh media.");
            }
            if (!entry.Supported)
            {
                return (false, "Connected phone does not support media controls.");
            }
            if (!_enabledDevices.Contains(deviceId) || _windowsLocalDisplayPaused)
            {
                return (false, "Enable media controls to refresh playback state.");
            }
            if (reason == MediaRequestReasons.ManualRefresh &&
                entry.LastRefreshRequestedAtUtc is { } prev &&
                now - prev >= TimeSpan.Zero &&
                now - prev < ManualRefreshCooldown)
            {
                return (false, "Refresh requested recently. Wait a moment.");
            }

            rawJson = BuildRequestJson(reason);
            if (rawJson is null) return (false, "Could not build media refresh request.");

            entry.LastRefreshRequestedAtUtc = now;
            sessionId = entry.SessionId;
        }

        var sent = _sendRawEnvelope(deviceId, sessionId, rawJson);
        if (!sent)
        {
            lock (_gate)
            {
                if (_peers.TryGetValue(deviceId, out var entry) && entry.SessionId == sessionId)
                {
                    entry.LastRefreshRequestedAtUtc = null;
                }
            }
            return (false, "Could not send media refresh request.");
        }

        return (true, "Requested latest media state.");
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
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(sessionId)) return;
        if (serializedEnvelopeBytes > MediaControlsProtocolBounds.MaxEnvelopeBytes)
        {
            _log?.Invoke($"[Media] Rejected oversized frame from {ProtocolValidator.SanitizeForLog(deviceId, 32)}.");
            return;
        }

        switch (messageType)
        {
            case MessageTypes.MediaStatus:
                HandleStatusPayload(deviceId, sessionId, payload, serializedEnvelopeBytes);
                break;
            case MessageTypes.MediaState:
                HandleStatePayload(deviceId, sessionId, payload, serializedEnvelopeBytes);
                break;
            case MessageTypes.MediaArtwork:
                HandleArtworkPayload(deviceId, sessionId, payload, serializedEnvelopeBytes);
                break;
            case MessageTypes.MediaCommandAck:
                HandleCommandAckPayload(deviceId, sessionId, replyTo, payload, serializedEnvelopeBytes);
                break;
        }
    }

    public void SweepExpiredPendingCommands()
    {
        var anyExpired = false;
        var now = _now();
        lock (_gate)
        {
            foreach (var (deviceId, entry) in _peers)
            {
                anyExpired |= SweepExpiredPendingCommandsLocked(deviceId, entry, now);
            }
        }
        if (anyExpired) RaiseChangedSafely();
    }

    private void HandleStatusPayload(string deviceId, string sessionId, JsonElement? payload, int serializedEnvelopeBytes)
    {
        MediaStatusPayload? status;
        try { status = payload?.Deserialize<MediaStatusPayload>(ProtocolJson.Options); }
        catch (JsonException) { return; }

        var check = MediaControlsProtocolValidator.ValidateStatus(status, serializedEnvelopeBytes);
        if (!check.IsValid || status is null)
        {
            _log?.Invoke($"[Media] Rejected invalid media.status: {ProtocolValidator.SanitizeForLog(check.ErrorMessage, 128)}");
            return;
        }

        var updated = false;
        lock (_gate)
        {
            if (!_peers.TryGetValue(deviceId, out var entry) ||
                !entry.IsConnected ||
                !entry.Supported ||
                !string.Equals(entry.SessionId, sessionId, StringComparison.Ordinal))
            {
                return;
            }

            var now = _now();
            if (!TryConsumeWindowLocked(entry.InboundRateTimestamps, MaxInboundFramesPerWindow, InboundRateWindow, now))
            {
                return;
            }
            if (status.SequenceNumber <= entry.LastSequence) return;
            entry.LastSequence = status.SequenceNumber;
            entry.RemoteStatus = status;

            if (!string.Equals(status.SharingStatus, MediaSharingStatuses.Enabled, StringComparison.Ordinal))
            {
                ClearMediaCachesAndPendingLocked(entry);
            }
            else if (status.MetadataRedacted || _hideMediaMetadata)
            {
                entry.SessionArtworkCache.Clear();
                entry.ArtworkLruOrder.Clear();
                entry.PendingArtwork.Clear();
            }

            updated = true;
        }

        if (updated) RaiseChangedSafely();
    }

    private void HandleStatePayload(string deviceId, string sessionId, JsonElement? payload, int serializedEnvelopeBytes)
    {
        MediaStatePayload? rawState;
        try { rawState = payload?.Deserialize<MediaStatePayload>(ProtocolJson.Options); }
        catch (JsonException) { return; }

        var check = MediaControlsProtocolValidator.ValidateState(rawState, serializedEnvelopeBytes);
        if (!check.IsValid || rawState is null)
        {
            _log?.Invoke($"[Media] Rejected invalid media.state: {ProtocolValidator.SanitizeForLog(check.ErrorMessage, 128)}");
            return;
        }

        var updated = false;
        lock (_gate)
        {
            if (!_peers.TryGetValue(deviceId, out var entry) ||
                !entry.IsConnected ||
                !entry.Supported ||
                !string.Equals(entry.SessionId, sessionId, StringComparison.Ordinal))
            {
                return;
            }

            var now = _now();
            if (!TryConsumeWindowLocked(entry.InboundRateTimestamps, MaxInboundFramesPerWindow, InboundRateWindow, now))
            {
                return;
            }
            if (rawState.SequenceNumber <= entry.LastSequence) return;
            entry.LastSequence = rawState.SequenceNumber;

            if (!_enabledDevices.Contains(deviceId) ||
                _windowsLocalDisplayPaused ||
                (entry.RemoteStatus is { } rs && !string.Equals(rs.SharingStatus, MediaSharingStatuses.Enabled, StringComparison.Ordinal)))
            {
                ClearMediaCachesAndPendingLocked(entry);
                return;
            }

            PruneExpiredPendingArtworkLocked(entry, now);

            var incomingSessions = rawState.Sessions ?? [];
            var sanitizedSessions = _hideMediaMetadata
                ? incomingSessions.Select(StripMetadata).ToList()
                : incomingSessions.ToList();

            var newKeys = sanitizedSessions.Select(s => s.SessionKey).ToHashSet(StringComparer.Ordinal);
            var disappeared = entry.KnownSessions.Keys.Where(k => !newKeys.Contains(k)).ToList();
            foreach (var oldKey in disappeared)
            {
                MarkSessionDestroyedLocked(entry, oldKey);
            }

            entry.KnownSessions.Clear();
            foreach (var item in sanitizedSessions)
            {
                entry.KnownSessions[item.SessionKey] = item;

                if (_hideMediaMetadata || item.ArtworkHash is null)
                {
                    RemoveCachedArtworkForSessionLocked(entry, item.SessionKey);
                    entry.PendingArtwork.Remove(item.SessionKey);
                    continue;
                }

                // Resolve staged artwork arrived ahead of state, or discard mismatched staged/cached artwork.
                if (entry.PendingArtwork.TryGetValue(item.SessionKey, out var staged))
                {
                    entry.PendingArtwork.Remove(item.SessionKey);
                    if (string.Equals(staged.ArtworkHash, item.ArtworkHash, StringComparison.Ordinal))
                    {
                        UpsertCachedArtworkLocked(
                            entry,
                            new CachedMediaArtwork(
                                staged.SessionKey,
                                staged.ArtworkHash,
                                staged.MimeType,
                                staged.Width,
                                staged.Height,
                                staged.EncodedBytes));
                    }
                }

                if (entry.SessionArtworkCache.TryGetValue(item.SessionKey, out var cached) &&
                    !string.Equals(cached.ArtworkHash, item.ArtworkHash, StringComparison.Ordinal))
                {
                    RemoveCachedArtworkForSessionLocked(entry, item.SessionKey);
                }
            }

            entry.LatestState = rawState with { Sessions = sanitizedSessions };
            if (entry.SelectedSessionKey is null || !entry.KnownSessions.ContainsKey(entry.SelectedSessionKey))
            {
                entry.SelectedSessionKey = rawState.ActiveSessionKey ?? sanitizedSessions.FirstOrDefault()?.SessionKey;
            }
            updated = true;
        }

        if (updated) RaiseChangedSafely();
    }

    private void HandleArtworkPayload(string deviceId, string sessionId, JsonElement? payload, int serializedEnvelopeBytes)
    {
        MediaArtworkPayload? art;
        try { art = payload?.Deserialize<MediaArtworkPayload>(ProtocolJson.Options); }
        catch (JsonException) { return; }

        var check = MediaControlsProtocolValidator.ValidateArtwork(art, out var encodedBytes, serializedEnvelopeBytes);
        if (!check.IsValid || art is null || encodedBytes is null)
        {
            _log?.Invoke($"[Media] Rejected invalid media.artwork: {ProtocolValidator.SanitizeForLog(check.ErrorMessage, 128)}");
            return;
        }

        var updated = false;
        lock (_gate)
        {
            if (!_peers.TryGetValue(deviceId, out var entry) ||
                !entry.IsConnected ||
                !entry.Supported ||
                !string.Equals(entry.SessionId, sessionId, StringComparison.Ordinal))
            {
                return;
            }

            var now = _now();
            if (!TryConsumeWindowLocked(entry.InboundRateTimestamps, MaxInboundFramesPerWindow, InboundRateWindow, now))
            {
                return;
            }
            if (art.SequenceNumber <= entry.LastSequence) return;
            entry.LastSequence = art.SequenceNumber;

            if (!_enabledDevices.Contains(deviceId) ||
                _windowsLocalDisplayPaused ||
                _hideMediaMetadata ||
                (entry.RemoteStatus is { } rs &&
                 (!string.Equals(rs.SharingStatus, MediaSharingStatuses.Enabled, StringComparison.Ordinal) || rs.MetadataRedacted)))
            {
                return;
            }

            // Never accept artwork for a previously destroyed/removed session.
            if (entry.DestroyedSessionKeys.Contains(art.SessionKey))
            {
                return;
            }

            PruneExpiredPendingArtworkLocked(entry, now);

            if (entry.KnownSessions.TryGetValue(art.SessionKey, out var known))
            {
                if (string.Equals(known.ArtworkHash, art.ArtworkHash, StringComparison.Ordinal))
                {
                    entry.PendingArtwork.Remove(art.SessionKey);
                    UpsertCachedArtworkLocked(
                        entry,
                        new CachedMediaArtwork(
                            art.SessionKey,
                            art.ArtworkHash,
                            art.MimeType,
                            art.Width,
                            art.Height,
                            encodedBytes));
                    updated = true;
                }
                else
                {
                    StagePendingArtworkLocked(
                        entry,
                        new StagedArtwork(
                            art.SessionKey,
                            art.ArtworkHash,
                            art.MimeType,
                            art.Width,
                            art.Height,
                            encodedBytes,
                            now));
                }
            }
            else
            {
                // Hold unrendered briefly in bounded staging if artwork arrived right before its media.state.
                StagePendingArtworkLocked(
                    entry,
                    new StagedArtwork(
                        art.SessionKey,
                        art.ArtworkHash,
                        art.MimeType,
                        art.Width,
                        art.Height,
                        encodedBytes,
                        now));
            }
        }

        if (updated) RaiseChangedSafely();
    }

    private void HandleCommandAckPayload(
        string deviceId,
        string sessionId,
        string? replyTo,
        JsonElement? payload,
        int serializedEnvelopeBytes)
    {
        MediaCommandAckPayload? ack;
        try { ack = payload?.Deserialize<MediaCommandAckPayload>(ProtocolJson.Options); }
        catch (JsonException) { return; }

        var check = MediaControlsProtocolValidator.ValidateCommandAck(ack, replyTo, serializedEnvelopeBytes);
        if (!check.IsValid || ack is null || string.IsNullOrWhiteSpace(replyTo))
        {
            return;
        }

        var updated = false;
        lock (_gate)
        {
            if (!_peers.TryGetValue(deviceId, out var entry) ||
                !entry.IsConnected ||
                !entry.Supported ||
                !string.Equals(entry.SessionId, sessionId, StringComparison.Ordinal))
            {
                return;
            }

            var now = _now();
            if (!TryConsumeWindowLocked(entry.InboundRateTimestamps, MaxInboundFramesPerWindow, InboundRateWindow, now))
            {
                return;
            }
            if (ack.SequenceNumber <= entry.LastSequence) return;
            entry.LastSequence = ack.SequenceNumber;

            SweepExpiredPendingCommandsLocked(deviceId, entry, now);

            if (!entry.PendingCommands.TryGetValue(replyTo, out var pending))
            {
                // Ignore duplicate, late (post-timeout), unknown, or cross-session acknowledgements.
                return;
            }
            if (!string.Equals(pending.SessionId, sessionId, StringComparison.Ordinal))
            {
                return;
            }

            entry.PendingCommands.Remove(replyTo);
            var isErr = !string.Equals(ack.Status, MediaCommandAckStatuses.Executed, StringComparison.Ordinal);
            var msg = isErr
                ? (ack.Detail ?? DescribeAckFailure(ack.Status))
                : string.Empty;
            entry.LastCommandFeedback = new MediaCommandFeedback(replyTo, ack.Command, ack.Status, msg, isErr, now);
            updated = true;
        }

        if (updated) RaiseChangedSafely();
    }

    private bool SweepExpiredPendingCommandsLocked(string deviceId, PeerEntry entry, DateTimeOffset now)
    {
        if (entry.PendingCommands.Count == 0) return false;
        List<PendingCommandEntry>? expired = null;
        foreach (var item in entry.PendingCommands.Values)
        {
            if (now >= item.DeadlineUtc)
            {
                expired ??= [];
                expired.Add(item);
            }
        }
        if (expired is null) return false;

        foreach (var item in expired)
        {
            entry.PendingCommands.Remove(item.EnvelopeId);
            entry.LastCommandFeedback = new MediaCommandFeedback(
                item.EnvelopeId,
                item.Command,
                MediaCommandAckStatuses.Failed,
                "Media command timed out (no response from phone).",
                true,
                now);
        }
        _log?.Invoke($"[Media] {expired.Count} command(s) timed out for {ProtocolValidator.SanitizeForLog(deviceId, 32)}.");
        return true;
    }

    private static void MarkSessionDestroyedLocked(PeerEntry entry, string sessionKey)
    {
        if (entry.DestroyedSessionKeys.Add(sessionKey))
        {
            entry.DestroyedSessionOrder.Enqueue(sessionKey);
            while (entry.DestroyedSessionOrder.Count > MaxDestroyedSessionTombstones)
            {
                var evicted = entry.DestroyedSessionOrder.Dequeue();
                entry.DestroyedSessionKeys.Remove(evicted);
            }
        }
        RemoveCachedArtworkForSessionLocked(entry, sessionKey);
        entry.PendingArtwork.Remove(sessionKey);
    }

    private static void PruneExpiredPendingArtworkLocked(PeerEntry entry, DateTimeOffset now)
    {
        if (entry.PendingArtwork.Count == 0) return;
        var expired = entry.PendingArtwork
            .Where(kv => now - kv.Value.StagedAtUtc > PendingArtworkTtl)
            .Select(kv => kv.Key)
            .ToList();
        foreach (var key in expired)
        {
            entry.PendingArtwork.Remove(key);
        }
    }

    private static void StagePendingArtworkLocked(PeerEntry entry, StagedArtwork staged)
    {
        entry.PendingArtwork[staged.SessionKey] = staged;
        while (entry.PendingArtwork.Count > MaxPendingArtworkEntriesPerDevice ||
               entry.PendingArtwork.Values.Sum(v => v.EncodedBytes.Length) > MaxPendingArtworkBytesPerDevice)
        {
            var oldestKey = entry.PendingArtwork.OrderBy(kv => kv.Value.StagedAtUtc).First().Key;
            entry.PendingArtwork.Remove(oldestKey);
        }
    }

    private static void UpsertCachedArtworkLocked(PeerEntry entry, CachedMediaArtwork artwork)
    {
        entry.SessionArtworkCache[artwork.SessionKey] = artwork;
        entry.ArtworkLruOrder.Remove(artwork.SessionKey);
        entry.ArtworkLruOrder.AddLast(artwork.SessionKey);
        while (entry.SessionArtworkCache.Count > MaxCachedArtworkEntriesPerDevice && entry.ArtworkLruOrder.First is { } first)
        {
            entry.ArtworkLruOrder.RemoveFirst();
            entry.SessionArtworkCache.Remove(first.Value);
        }
    }

    private static void RemoveCachedArtworkForSessionLocked(PeerEntry entry, string sessionKey)
    {
        entry.SessionArtworkCache.Remove(sessionKey);
        entry.ArtworkLruOrder.Remove(sessionKey);
    }

    private static bool ClearMediaCachesAndPendingLocked(PeerEntry entry)
    {
        var hadData = entry.LatestState is not null ||
            entry.KnownSessions.Count > 0 ||
            entry.SessionArtworkCache.Count > 0 ||
            entry.PendingArtwork.Count > 0 ||
            entry.PendingCommands.Count > 0 ||
            entry.SelectedSessionKey is not null;

        entry.LatestState = null;
        entry.SelectedSessionKey = null;
        entry.KnownSessions.Clear();
        entry.SessionArtworkCache.Clear();
        entry.ArtworkLruOrder.Clear();
        entry.PendingArtwork.Clear();
        entry.PendingCommands.Clear();
        return hadData;
    }

    private static MediaSessionItem StripMetadata(MediaSessionItem item) =>
        item with
        {
            Title = null,
            Artist = null,
            Album = null,
            ArtworkHash = null
        };

    private static bool TryConsumeWindowLocked(
        Queue<DateTimeOffset> windowQueue,
        int maxCount,
        TimeSpan duration,
        DateTimeOffset now)
    {
        while (windowQueue.Count > 0 && now - windowQueue.Peek() > duration)
        {
            windowQueue.Dequeue();
        }
        if (windowQueue.Count >= maxCount) return false;
        windowQueue.Enqueue(now);
        return true;
    }

    private string? BuildRequestJson(string reason)
    {
        var req = new MediaRequestPayload(reason);
        var envId = Guid.NewGuid().ToString("N");
        var check = MediaControlsProtocolValidator.ValidateRequest(req, envId);
        if (!check.IsValid) return null;

        var env = new ProtocolEnvelope(
            V: ProtocolNegotiator.CurrentProtocolVersion,
            Type: MessageTypes.MediaRequest,
            Id: envId,
            TimestampUtc: _now(),
            Payload: JsonSerializer.SerializeToElement(req, ProtocolJson.Options));
        var packed = ProtocolEnvelopeSerializer.SerializeAndValidate(env, MediaControlsProtocolBounds.MaxEnvelopeBytes);
        return packed.IsValid ? packed.RawJson : null;
    }

    private DeviceMediaState BuildStateLocked(string deviceId, PeerEntry entry)
    {
        var enabled = _enabledDevices.Contains(deviceId);
        var visible = enabled && !_windowsLocalDisplayPaused;

        Dictionary<string, CachedMediaArtwork> artCopy;
        if (!visible || _hideMediaMetadata)
        {
            artCopy = [];
        }
        else
        {
            artCopy = new Dictionary<string, CachedMediaArtwork>(entry.SessionArtworkCache.Count, StringComparer.Ordinal);
            foreach (var (key, cached) in entry.SessionArtworkCache)
            {
                if (entry.KnownSessions.TryGetValue(key, out var item) &&
                    string.Equals(item.ArtworkHash, cached.ArtworkHash, StringComparison.Ordinal))
                {
                    artCopy[key] = cached;
                }
            }
        }

        return new DeviceMediaState(
            DeviceId: deviceId,
            IsConnected: entry.IsConnected,
            SupportedByPeer: entry.Supported,
            WindowsEnabled: enabled,
            WindowsLocalDisplayPaused: _windowsLocalDisplayPaused,
            HideMediaMetadata: _hideMediaMetadata,
            RemoteStatus: entry.RemoteStatus,
            LatestState: visible ? entry.LatestState : null,
            SelectedSessionKey: visible ? entry.SelectedSessionKey : null,
            ArtworkBySessionKey: artCopy,
            PendingCommandCount: entry.PendingCommands.Count,
            LastCommandFeedback: entry.LastCommandFeedback);
    }

    private static string DescribeUnavailableStatus(string status) => status switch
    {
        MediaSharingStatuses.Disabled => "Enable Media controls in Nexus on your phone.",
        MediaSharingStatuses.PermissionDenied => "Grant Notification access in Nexus on your phone.",
        MediaSharingStatuses.ListenerDisconnected => "Reconnect Notification access in Nexus on your phone.",
        MediaSharingStatuses.SharingPaused => "Media sharing is paused on your phone.",
        _ => "Media controls unavailable."
    };

    private static string DescribeAckFailure(string status) => status switch
    {
        MediaCommandAckStatuses.Unsupported => "This player does not support that control.",
        MediaCommandAckStatuses.SessionNotFound => "That player session ended.",
        MediaCommandAckStatuses.PermissionDenied => "Notification access is required on phone.",
        MediaCommandAckStatuses.ListenerDisconnected => "Media listener is temporarily disconnected on phone.",
        MediaCommandAckStatuses.Disabled => "Media sharing is turned off on phone.",
        MediaCommandAckStatuses.SharingPaused => "Media sharing is paused on phone.",
        MediaCommandAckStatuses.RateLimited => "Media commands are being rate limited.",
        MediaCommandAckStatuses.InvalidParameter => "Media command parameter was rejected.",
        _ => "Media command failed."
    };

    private void RaiseChangedSafely()
    {
        try { MediaStateChanged?.Invoke(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timeoutSweepTimer?.Dispose();
    }
}
