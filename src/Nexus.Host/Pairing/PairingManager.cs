using System.Collections.Concurrent;
using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Nexus.Core.Protocol;
using Nexus.Core.Security;
using Nexus.Host.Security;
using Nexus.Host.Storage;

namespace Nexus.Host.Pairing;

public sealed record PendingApprovalRequest(
    string PairingId,
    string DeviceId,
    string DeviceName,
    string DeviceKind,
    string PublicKeySpkiBase64);

public sealed record PairingSessionInfo(
    string PairingId,
    byte[] SecretBytes,
    string SecretBase64Url,
    DateTimeOffset ExpiresAtUtc);

public sealed record PairingRequestOutcome(
    bool Accepted,
    PairChallengePayload? Challenge = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record PairingCommitOutcome(
    bool Accepted,
    PairAckPayload? Ack = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>
/// Manages single-use QR pairing sessions, per-IP rate limiting (5-attempt cooldown),
/// non-blocking user approval bound to exact device identity, and idempotent ack recovery
/// requiring fresh proof of private-key possession.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PairingManager
{
    public static readonly TimeSpan DefaultPairingTtl = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan ChallengeTtl = TimeSpan.FromSeconds(30);
    public const int MaxFailuresBeforeCooldown = 5;
    public static readonly TimeSpan CooldownDuration = TimeSpan.FromSeconds(60);

    private readonly HostIdentityManager _hostIdentity;
    private readonly string _hostName;
    private readonly string _tlsCertSha256;
    private readonly TrustedDeviceStore _store;
    private readonly Func<PendingApprovalRequest, CancellationToken, Task<bool>> _approvalCallback;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Action<string>? _onSessionClosed;

    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, IpFailureState> _ipFailures = new();
    private ActiveSession? _activeSession;

    public PairingManager(
        HostIdentityManager hostIdentity,
        string hostName,
        string tlsCertSha256,
        TrustedDeviceStore store,
        Func<PendingApprovalRequest, CancellationToken, Task<bool>> approvalCallback,
        Func<DateTimeOffset>? utcNow = null,
        Action<string>? onSessionClosed = null)
    {
        _hostIdentity = hostIdentity;
        _hostName = hostName;
        _tlsCertSha256 = tlsCertSha256.Trim().ToUpperInvariant();
        _store = store;
        _approvalCallback = approvalCallback;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _onSessionClosed = onSessionClosed;
    }

    public QrPairingPayload CreatePairingSession(IReadOnlyList<string> endpoints, TimeSpan? ttl = null)
    {
        var now = _utcNow();
        var secretBytes = RandomNumberGenerator.GetBytes(32);
        var secretBase64Url = Base64UrlEncode(secretBytes);
        var pairingId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var expiresAt = now.Add(ttl ?? DefaultPairingTtl);

        string? previousPairingId;
        lock (_lock)
        {
            previousPairingId = _activeSession?.PairingId;
            _activeSession = new ActiveSession(pairingId, secretBytes, expiresAt);
        }

        if (previousPairingId is not null)
        {
            _onSessionClosed?.Invoke(previousPairingId);
        }

        return new QrPairingPayload(
            V: 1,
            PairingId: pairingId,
            Secret: secretBase64Url,
            HostDeviceId: _hostIdentity.DeviceId,
            HostName: _hostName,
            HostPublicKey: _hostIdentity.PublicKeySpkiBase64,
            TlsCertSha256: _tlsCertSha256,
            Endpoints: endpoints,
            ExpiresAtUtc: expiresAt);
    }

    public async Task<PairingRequestOutcome> HandlePairRequestAsync(
        string connectionSessionId,
        IPAddress? remoteIp,
        PairRequestPayload? request,
        CancellationToken ct)
    {
        var now = _utcNow();
        var ipKey = remoteIp?.ToString() ?? "unknown";

        if (IsIpInCooldown(ipKey, now, out var retryAfterSeconds))
        {
            return new PairingRequestOutcome(
                false,
                ErrorCode: ProtocolErrorCodes.RateLimited,
                ErrorMessage: $"Too many failed pairing attempts. Retry in {retryAfterSeconds}s.");
        }

        if (request is null
            || string.IsNullOrWhiteSpace(request.PairingId)
            || string.IsNullOrWhiteSpace(request.DeviceName)
            || string.IsNullOrWhiteSpace(request.DeviceKind)
            || string.IsNullOrWhiteSpace(request.HmacProofBase64))
        {
            return new PairingRequestOutcome(false, ErrorCode: ProtocolErrorCodes.InvalidEnvelope, ErrorMessage: "Invalid pair.request payload.");
        }

        if (!DeviceIdentity.VerifyDeviceIdMatchesPublicKey(request.DeviceId, request.PublicKeySpkiBase64, out _))
        {
            RecordFailure(ipKey, now);
            return new PairingRequestOutcome(false, ErrorCode: ProtocolErrorCodes.Unauthorized, ErrorMessage: "deviceId does not match publicKeySpkiBase64.");
        }

        byte[] hmacProvided;
        try
        {
            hmacProvided = Convert.FromBase64String(request.HmacProofBase64.Trim());
        }
        catch (FormatException)
        {
            RecordFailure(ipKey, now);
            return new PairingRequestOutcome(false, ErrorCode: ProtocolErrorCodes.Unauthorized, ErrorMessage: "Invalid HMAC proof encoding.");
        }

        ActiveSession? session;
        bool isRecovery = false;

        lock (_lock)
        {
            session = _activeSession;
            if (session is null || !string.Equals(session.PairingId, request.PairingId, StringComparison.Ordinal))
            {
                RecordFailure(ipKey, now);
                return new PairingRequestOutcome(false, ErrorCode: ProtocolErrorCodes.PairingRejected, ErrorMessage: "No matching active pairing session.");
            }

            if (now > session.ExpiresAtUtc)
            {
                session.State = SessionState.Expired;
                _onSessionClosed?.Invoke(session.PairingId);
                return new PairingRequestOutcome(false, ErrorCode: ProtocolErrorCodes.PairingExpired, ErrorMessage: "Pairing session has expired.");
            }

            var expectedHmac = DeviceIdentity.ComputePairingProofHmac(
                session.SecretBytes,
                request.PairingId,
                request.DeviceId,
                _hostIdentity.DeviceId,
                request.PublicKeySpkiBase64);

            if (hmacProvided.Length != expectedHmac.Length
                || !CryptographicOperations.FixedTimeEquals(hmacProvided, expectedHmac))
            {
                RecordFailure(ipKey, now);
                return new PairingRequestOutcome(false, ErrorCode: ProtocolErrorCodes.Unauthorized, ErrorMessage: "Invalid pairing secret proof.");
            }

            if (session.State == SessionState.Consumed)
            {
                // Allow recovery ONLY for the exact committed device, and still require fresh pair.commit signature.
                if (_store.IsCommittedPairingForDevice(request.PairingId, request.DeviceId, request.PublicKeySpkiBase64, now))
                {
                    isRecovery = true;
                }
                else
                {
                    return new PairingRequestOutcome(false, ErrorCode: ProtocolErrorCodes.PairingRejected, ErrorMessage: "Pairing session already consumed.");
                }
            }
            else if (session.State != SessionState.Active)
            {
                return new PairingRequestOutcome(false, ErrorCode: ProtocolErrorCodes.PairingRejected, ErrorMessage: "Another pairing attempt is already in progress.");
            }
            else
            {
                session.State = SessionState.AwaitingApproval;
                session.PendingConnectionId = connectionSessionId;
                session.PendingDeviceId = request.DeviceId;
                session.PendingDeviceName = request.DeviceName;
                session.PendingDeviceKind = request.DeviceKind;
                session.PendingPublicKeySpkiBase64 = request.PublicKeySpkiBase64;
            }
        }

        if (!isRecovery)
        {
            bool approved;
            try
            {
                var approvalReq = new PendingApprovalRequest(
                    request.PairingId,
                    request.DeviceId,
                    request.DeviceName,
                    request.DeviceKind,
                    request.PublicKeySpkiBase64);
                approved = await _approvalCallback(approvalReq, ct);
            }
            catch
            {
                approved = false;
            }

            if (!approved)
            {
                lock (_lock)
                {
                    if (_activeSession == session && session.State == SessionState.AwaitingApproval)
                    {
                        session.State = SessionState.Aborted;
                    }
                }
                _onSessionClosed?.Invoke(session.PairingId);
                return new PairingRequestOutcome(false, ErrorCode: ProtocolErrorCodes.PairingRejected, ErrorMessage: "Pairing rejected by host user.");
            }
        }

        var nonceBase64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var challengeExpires = _utcNow().Add(ChallengeTtl);

        lock (_lock)
        {
            if (_activeSession != session || _utcNow() > session.ExpiresAtUtc)
            {
                return new PairingRequestOutcome(false, ErrorCode: ProtocolErrorCodes.PairingExpired, ErrorMessage: "Pairing session expired.");
            }

            if (!isRecovery)
            {
                if (session.State != SessionState.AwaitingApproval
                    || !string.Equals(session.PendingConnectionId, connectionSessionId, StringComparison.Ordinal)
                    || !string.Equals(session.PendingDeviceId, request.DeviceId, StringComparison.Ordinal))
                {
                    return new PairingRequestOutcome(false, ErrorCode: ProtocolErrorCodes.PairingRejected, ErrorMessage: "Pairing state changed.");
                }
                session.State = SessionState.ChallengeIssued;
            }
            else
            {
                session.RecoveryConnectionId = connectionSessionId;
            }

            session.ChallengeNonceBase64 = nonceBase64;
            session.ChallengeExpiresAtUtc = challengeExpires;
        }

        _ipFailures.TryRemove(ipKey, out _);

        return new PairingRequestOutcome(
            true,
            Challenge: new PairChallengePayload(request.PairingId, nonceBase64, _hostIdentity.DeviceId, challengeExpires));
    }

    public PairingCommitOutcome HandlePairCommit(
        string connectionSessionId,
        PairCommitPayload? commit)
    {
        var now = _utcNow();
        if (commit is null
            || string.IsNullOrWhiteSpace(commit.PairingId)
            || string.IsNullOrWhiteSpace(commit.DeviceId)
            || string.IsNullOrWhiteSpace(commit.SignatureBase64))
        {
            return new PairingCommitOutcome(false, ErrorCode: ProtocolErrorCodes.InvalidEnvelope, ErrorMessage: "Invalid pair.commit payload.");
        }

        ActiveSession? session;
        bool isRecovery;
        string? nonce;
        string? pkBase64;
        string? devName;
        string? devKind;

        lock (_lock)
        {
            session = _activeSession;
            if (session is null || !string.Equals(session.PairingId, commit.PairingId, StringComparison.Ordinal))
            {
                return new PairingCommitOutcome(false, ErrorCode: ProtocolErrorCodes.PairingRejected, ErrorMessage: "No matching pairing session.");
            }

            if (now > session.ExpiresAtUtc || session.ChallengeExpiresAtUtc is null || now > session.ChallengeExpiresAtUtc.Value)
            {
                return new PairingCommitOutcome(false, ErrorCode: ProtocolErrorCodes.PairingExpired, ErrorMessage: "Pairing challenge expired.");
            }

            isRecovery = session.State == SessionState.Consumed;
            var expectedConn = isRecovery ? session.RecoveryConnectionId : session.PendingConnectionId;

            if ((!isRecovery && session.State != SessionState.ChallengeIssued)
                || !string.Equals(expectedConn, connectionSessionId, StringComparison.Ordinal)
                || !string.Equals(session.PendingDeviceId, commit.DeviceId, StringComparison.Ordinal))
            {
                return new PairingCommitOutcome(false, ErrorCode: ProtocolErrorCodes.PairingRejected, ErrorMessage: "Unexpected pair.commit for current session.");
            }

            nonce = session.ChallengeNonceBase64;
            pkBase64 = session.PendingPublicKeySpkiBase64;
            devName = session.PendingDeviceName;
            devKind = session.PendingDeviceKind;
        }

        if (nonce is null || pkBase64 is null || devName is null || devKind is null)
        {
            return new PairingCommitOutcome(false, ErrorCode: ProtocolErrorCodes.InternalError, ErrorMessage: "Incomplete pairing state.");
        }

        var spkiBytes = Convert.FromBase64String(pkBase64);
        var transcript = DeviceIdentity.BuildPairingCommitTranscript(
            commit.PairingId,
            nonce,
            _hostIdentity.DeviceId,
            commit.DeviceId,
            _tlsCertSha256);

        if (!DeviceIdentity.VerifyDerBase64(spkiBytes, transcript, commit.SignatureBase64))
        {
            return new PairingCommitOutcome(false, ErrorCode: ProtocolErrorCodes.Unauthorized, ErrorMessage: "Invalid ECDSA signature in pair.commit.");
        }

        if (!isRecovery)
        {
            var record = new TrustedDeviceRecord(
                DeviceId: commit.DeviceId,
                DeviceName: devName,
                DeviceKind: devKind,
                PublicKeySpkiBase64: pkBase64,
                PairedAtUtc: now,
                LastSeenAtUtc: now,
                RevokedAtUtc: null);

            _store.CommitPairingTransactionally(commit.PairingId, session.ExpiresAtUtc, record);

            lock (_lock)
            {
                if (_activeSession == session)
                {
                    session.State = SessionState.Consumed;
                    session.ChallengeNonceBase64 = null;
                }
            }
            _onSessionClosed?.Invoke(commit.PairingId);
        }
        else
        {
            if (!_store.IsCommittedPairingForDevice(commit.PairingId, commit.DeviceId, pkBase64, now))
            {
                return new PairingCommitOutcome(false, ErrorCode: ProtocolErrorCodes.PairingRejected, ErrorMessage: "Pairing recovery denied.");
            }

            lock (_lock)
            {
                if (_activeSession == session)
                {
                    session.ChallengeNonceBase64 = null;
                    session.RecoveryConnectionId = null;
                }
            }
        }

        var ackTranscript = DeviceIdentity.BuildPairingAckTranscript(
            commit.PairingId,
            _hostIdentity.DeviceId,
            commit.DeviceId,
            _tlsCertSha256);
        var hostSig = DeviceIdentity.SignDerBase64(_hostIdentity.PrivateKey, ackTranscript);

        return new PairingCommitOutcome(
            true,
            Ack: new PairAckPayload(
                PairingId: commit.PairingId,
                HostDeviceId: _hostIdentity.DeviceId,
                HostName: _hostName,
                HostPublicKeySpkiBase64: _hostIdentity.PublicKeySpkiBase64,
                HostSignatureBase64: hostSig));
    }

    public bool CancelActiveSession()
    {
        string? cancelledId = null;
        lock (_lock)
        {
            if (_activeSession is not null && _activeSession.State is SessionState.Active or SessionState.AwaitingApproval or SessionState.ChallengeIssued)
            {
                _activeSession.State = SessionState.Aborted;
                cancelledId = _activeSession.PairingId;
            }
        }

        if (cancelledId is not null)
        {
            _onSessionClosed?.Invoke(cancelledId);
            return true;
        }

        return false;
    }

    public void AbortForConnection(string connectionSessionId)
    {
        lock (_lock)
        {
            if (_activeSession is not null
                && _activeSession.State is SessionState.AwaitingApproval or SessionState.ChallengeIssued
                && string.Equals(_activeSession.PendingConnectionId, connectionSessionId, StringComparison.Ordinal))
            {
                // Allow retry within TTL if dropped before commit.
                _activeSession.State = SessionState.Active;
                _activeSession.PendingConnectionId = null;
                _activeSession.ChallengeNonceBase64 = null;
            }
        }
    }

    private bool IsIpInCooldown(string ipKey, DateTimeOffset now, out int retryAfterSeconds)
    {
        if (_ipFailures.TryGetValue(ipKey, out var state) && state.CooldownUntilUtc > now)
        {
            retryAfterSeconds = (int)Math.Ceiling((state.CooldownUntilUtc - now).TotalSeconds);
            return true;
        }
        retryAfterSeconds = 0;
        return false;
    }

    private void RecordFailure(string ipKey, DateTimeOffset now)
    {
        _ipFailures.AddOrUpdate(
            ipKey,
            _ => new IpFailureState(1, now.AddSeconds(1)),
            (_, prev) =>
            {
                var count = prev.FailureCount + 1;
                var backoff = count >= MaxFailuresBeforeCooldown
                    ? CooldownDuration
                    : TimeSpan.FromSeconds(Math.Pow(2, Math.Min(count - 1, 3)));
                return new IpFailureState(count, now.Add(backoff));
            });
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private enum SessionState
    {
        Active,
        AwaitingApproval,
        ChallengeIssued,
        Consumed,
        Aborted,
        Expired
    }

    private sealed class ActiveSession
    {
        public ActiveSession(string pairingId, byte[] secretBytes, DateTimeOffset expiresAtUtc)
        {
            PairingId = pairingId;
            SecretBytes = secretBytes;
            ExpiresAtUtc = expiresAtUtc;
        }

        public string PairingId { get; }
        public byte[] SecretBytes { get; }
        public DateTimeOffset ExpiresAtUtc { get; }
        public SessionState State { get; set; } = SessionState.Active;
        public string? PendingConnectionId { get; set; }
        public string? RecoveryConnectionId { get; set; }
        public string? PendingDeviceId { get; set; }
        public string? PendingDeviceName { get; set; }
        public string? PendingDeviceKind { get; set; }
        public string? PendingPublicKeySpkiBase64 { get; set; }
        public string? ChallengeNonceBase64 { get; set; }
        public DateTimeOffset? ChallengeExpiresAtUtc { get; set; }
    }

    private sealed record IpFailureState(int FailureCount, DateTimeOffset CooldownUntilUtc);
}
