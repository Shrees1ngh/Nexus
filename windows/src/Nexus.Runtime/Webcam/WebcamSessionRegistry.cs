using Nexus.Core.Protocol;

namespace Nexus.Runtime.Webcam;

/// <summary>
/// Manages authenticated webcam streaming sessions bound to a trusted device,
/// short-lived session token, and monotonic stream generation.
/// </summary>
public sealed class WebcamSessionRegistry
{
    public sealed record ActiveSession(
        string SessionId,
        string DeviceId,
        string DeviceName,
        string SessionToken,
        ulong StreamGeneration,
        DateTimeOffset CreatedAtUtc,
        DateTimeOffset ExpiresAtUtc,
        int Width,
        int Height,
        int Fps);

    private readonly object _gate = new();
    private ActiveSession? _current;

    public ActiveSession? Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public ActiveSession Authorize(string deviceId, string deviceName, int width, int height, int fps, TimeSpan? ttl = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        var now = DateTimeOffset.UtcNow;
        var tokenBytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToHexStringLower(tokenBytes);
        var session = new ActiveSession(
            SessionId: Guid.NewGuid().ToString("N"),
            DeviceId: deviceId,
            DeviceName: string.IsNullOrWhiteSpace(deviceName) ? deviceId : deviceName,
            SessionToken: token,
            StreamGeneration: 1,
            CreatedAtUtc: now,
            ExpiresAtUtc: now.Add(ttl ?? TimeSpan.FromMinutes(30)),
            Width: width,
            Height: height,
            Fps: fps);

        lock (_gate)
        {
            _current = session;
        }
        return session;
    }

    public bool ValidateVideoToken(string? sessionId, string? token, out ActiveSession? session, out string? rejectReason)
    {
        lock (_gate)
        {
            session = null;
            rejectReason = null;
            var cur = _current;
            if (cur is null)
            {
                rejectReason = "No authorized webcam session is active.";
                return false;
            }
            if (DateTimeOffset.UtcNow > cur.ExpiresAtUtc)
            {
                _current = null;
                rejectReason = "Webcam session token expired.";
                return false;
            }
            if (!string.Equals(cur.SessionId, sessionId, StringComparison.Ordinal))
            {
                rejectReason = "Session identifier mismatch.";
                return false;
            }
            if (string.IsNullOrEmpty(token) ||
                !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.UTF8.GetBytes(cur.SessionToken),
                    System.Text.Encoding.UTF8.GetBytes(token)))
            {
                rejectReason = "Invalid session token.";
                return false;
            }

            session = cur;
            return true;
        }
    }

    public bool ValidatePacketGeneration(string sessionId, ulong streamGeneration)
    {
        lock (_gate)
        {
            var cur = _current;
            if (cur is null || !string.Equals(cur.SessionId, sessionId, StringComparison.Ordinal))
            {
                return false;
            }
            if (streamGeneration < cur.StreamGeneration)
            {
                return false; // Reject stale generation packets
            }
            if (streamGeneration > cur.StreamGeneration)
            {
                _current = cur with { StreamGeneration = streamGeneration };
            }
            return true;
        }
    }

    /// <summary>
    /// Extends the active session's token expiry while valid packets are actively flowing,
    /// so long calls (>30 min) can recover cleanly after transient Wi-Fi reconnects while
    /// idle/unused tokens remain short-lived.
    /// </summary>
    public void RefreshExpiry(string sessionId, TimeSpan ttl)
    {
        lock (_gate)
        {
            var cur = _current;
            if (cur is null || !string.Equals(cur.SessionId, sessionId, StringComparison.Ordinal))
            {
                return;
            }
            var candidate = DateTimeOffset.UtcNow.Add(ttl);
            if (candidate > cur.ExpiresAtUtc)
            {
                _current = cur with { ExpiresAtUtc = candidate };
            }
        }
    }

    public void Stop(string? sessionId = null)
    {
        lock (_gate)
        {
            if (_current is null) return;
            if (sessionId is null || string.Equals(_current.SessionId, sessionId, StringComparison.Ordinal))
            {
                _current = null;
            }
        }
    }
}

/// <summary>
/// Tracks live webcam binary stream metrics and validates Annex B NAL framing without
/// logging video payload content.
/// </summary>
public sealed class WebcamStreamMetrics
{
    public long PacketsReceived;
    public long BytesReceived;
    public long CodecConfigPackets;
    public long KeyFramePackets;
    public long InvalidPackets;
    public long StaleGenerationPackets;
    public int LastWidth;
    public int LastHeight;
    public int LastRotationDegrees;

    public static bool ContainsAnnexBStartCode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 4) return false;
        for (var i = 0; i <= payload.Length - 4; i++)
        {
            if (payload[i] == 0 && payload[i + 1] == 0 &&
                ((payload[i + 2] == 1) || (payload[i + 2] == 0 && payload[i + 3] == 1)))
            {
                return true;
            }
        }
        return false;
    }

    public void RecordValidPacket(WebcamBinaryProtocol.FramePacket packet)
    {
        Interlocked.Increment(ref PacketsReceived);
        Interlocked.Add(ref BytesReceived, packet.Payload.Length);
        if (packet.IsCodecConfig) Interlocked.Increment(ref CodecConfigPackets);
        if (packet.IsKeyFrame) Interlocked.Increment(ref KeyFramePackets);
        Volatile.Write(ref LastWidth, packet.Width);
        Volatile.Write(ref LastHeight, packet.Height);
        Volatile.Write(ref LastRotationDegrees, packet.RotationDegrees);
    }
}
