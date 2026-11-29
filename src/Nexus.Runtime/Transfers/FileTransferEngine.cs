using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Nexus.Core.Protocol;

namespace Nexus.Host.Transfers;

public sealed class FileTransferOptions
{
    public int BufferSizeBytes { get; init; } = 64 * 1024;
    public TimeSpan AuthorizationTtl { get; init; } = TimeSpan.FromMinutes(5);
    public int ProgressIntervalMs { get; init; } = 250;
    public TimeSpan UploadVerificationWaitTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public string DefaultReceiveDirectory { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Downloads",
        "Nexus");
    public Func<string, long?>? AvailableBytesProvider { get; init; }
}

public sealed record FileTransferSnapshot(
    string TransferId,
    string PeerDeviceId,
    FileTransferDirection Direction,
    string FileName,
    long TotalBytes,
    long BytesTransferred,
    long SpeedBytesPerSec,
    long? EtaSeconds,
    FileTransferState State,
    string? FinalFilePath = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? BatchId = null,
    int? BatchIndex = null,
    int? BatchTotalFiles = null,
    long? BatchTotalBytes = null);

internal sealed class TransferAuthorization
{
    public required string TransferId { get; init; }
    public required string PeerDeviceId { get; init; }
    public required FileTransferDirection Direction { get; init; }
    public required byte[] TokenBytes { get; init; }
    public required DateTimeOffset ExpiresAtUtc { get; init; }
    public bool Consumed { get; set; }
    public bool Revoked { get; set; }
}

internal sealed class TransferSession
{
    public required string TransferId { get; init; }
    public required string PeerDeviceId { get; init; }
    public required FileTransferDirection Direction { get; init; }
    public required string SanitizedFileName { get; init; }
    public required long TotalBytes { get; init; }
    public string? LocalSourcePath { get; init; }
    public string DestinationDirectory { get; set; } = string.Empty;
    public string? TempFilePath { get; set; }
    public string? FinalFilePath { get; set; }
    public string? ExpectedSha256Hex { get; set; }
    public string? ActualSha256Hex { get; set; }
    public long BytesTransferred { get; set; }
    public long SpeedBytesPerSec { get; set; }
    public long? EtaSeconds { get; set; }
    public FileTransferState State { get; set; } = FileTransferState.Offered;
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public string? BatchId { get; init; }
    public int? BatchIndex { get; init; }
    public int? BatchTotalFiles { get; init; }
    public long? BatchTotalBytes { get; init; }
    public CancellationTokenSource Cts { get; } = new();
    public TaskCompletionSource<FileCompletePayload>? RemoteCompleteTcs { get; set; }

    public FileTransferSnapshot ToSnapshot() => new(
        TransferId,
        PeerDeviceId,
        Direction,
        SanitizedFileName,
        TotalBytes,
        BytesTransferred,
        SpeedBytesPerSec,
        EtaSeconds,
        State,
        FinalFilePath,
        ErrorCode,
        ErrorMessage,
        BatchId,
        BatchIndex,
        BatchTotalFiles,
        BatchTotalBytes);
}

/// <summary>
/// Streaming, bounded-memory, transfer-token-authorized file transfer engine for Nexus.
/// Uses the authenticated WebSocket channel for control plane and Kestrel HTTPS endpoints
/// for raw binary streaming with incremental SHA-256 verification.
/// </summary>
public sealed class FileTransferEngine
{
    public const string DeviceIdHeader = "X-Nexus-Device-Id";
    public const string TransferTokenHeader = "X-Nexus-Transfer-Token";

    private readonly FileTransferOptions _options;
    private readonly Func<string, string, object, bool> _sendControlMessage;
    private readonly Func<string, bool> _isDeviceAuthorized;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Action<string>? _log;

    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, TransferSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TransferAuthorization> _authorizations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _activePeerTransfer = new(StringComparer.Ordinal);

    public event Action<FileTransferSnapshot>? TransferUpdated;

    public FileTransferEngine(
        Func<string, string, object, bool> sendControlMessage,
        Func<string, bool> isDeviceAuthorized,
        FileTransferOptions? options = null,
        Func<DateTimeOffset>? utcNow = null,
        Action<string>? log = null)
    {
        _sendControlMessage = sendControlMessage;
        _isDeviceAuthorized = isDeviceAuthorized;
        _options = options ?? new FileTransferOptions();
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _log = log;
    }

    public IReadOnlyList<FileTransferSnapshot> GetSnapshots()
    {
        lock (_lock)
        {
            return _sessions.Values.Select(s => s.ToSnapshot()).ToList();
        }
    }

    public FileTransferSnapshot? GetSnapshot(string transferId)
    {
        lock (_lock)
        {
            return _sessions.TryGetValue(transferId, out var s) ? s.ToSnapshot() : null;
        }
    }

    public (bool Accepted, string? TransferId, string? ErrorMessage) OfferOutgoingFile(
        string peerDeviceId,
        string localFilePath,
        string? batchId = null,
        int? batchIndex = null,
        int? batchTotalFiles = null,
        long? batchTotalBytes = null)
    {
        if (!_isDeviceAuthorized(peerDeviceId))
        {
            return (false, null, "Target device is not currently connected or authorized.");
        }

        if (string.IsNullOrWhiteSpace(localFilePath) || !File.Exists(localFilePath))
        {
            return (false, null, "Selected file does not exist.");
        }

        FileInfo fi;
        try
        {
            fi = new FileInfo(localFilePath);
        }
        catch (Exception ex)
        {
            return (false, null, $"Cannot inspect selected file: {ex.Message}");
        }

        var transferId = Guid.NewGuid().ToString("N");
        var sanitizedName = FileNameSanitizer.Sanitize(fi.Name);
        var session = new TransferSession
        {
            TransferId = transferId,
            PeerDeviceId = peerDeviceId,
            Direction = FileTransferDirection.WindowsToAndroid,
            SanitizedFileName = sanitizedName,
            TotalBytes = fi.Length,
            LocalSourcePath = fi.FullName,
            State = FileTransferState.Offered,
            BatchId = batchId,
            BatchIndex = batchIndex,
            BatchTotalFiles = batchTotalFiles,
            BatchTotalBytes = batchTotalBytes
        };

        lock (_lock)
        {
            if (_activePeerTransfer.ContainsKey(peerDeviceId))
            {
                return (false, null, "Another file transfer is already active for this device.");
            }
            _sessions[transferId] = session;
            _activePeerTransfer[peerDeviceId] = transferId;
        }

        var offer = new FileOfferPayload(
            TransferId: transferId,
            FileName: sanitizedName,
            FileSizeBytes: fi.Length,
            MimeType: null,
            Sha256Hex: null,
            BatchId: batchId,
            BatchIndex: batchIndex,
            BatchTotalFiles: batchTotalFiles,
            BatchTotalBytes: batchTotalBytes);

        if (!_sendControlMessage(peerDeviceId, MessageTypes.FileOffer, offer))
        {
            FailSession(session, "transport_unavailable", "Failed to send file offer to peer.", notifyPeer: false);
            return (false, null, "Failed to send file offer to peer.");
        }

        _log?.Invoke($"[Transfer] Offered '{sanitizedName}' ({fi.Length} bytes) to {peerDeviceId} (id={transferId}).");
        EmitUpdate(session);
        return (true, transferId, null);
    }

    public bool AcceptIncomingOffer(string transferId, string? destinationDirectory = null)
    {
        TransferSession? session;
        string rawToken;
        DateTimeOffset expiresAt;
        var destDir = string.IsNullOrWhiteSpace(destinationDirectory)
            ? _options.DefaultReceiveDirectory
            : Path.GetFullPath(destinationDirectory);

        lock (_lock)
        {
            if (!_sessions.TryGetValue(transferId, out session)) return false;
            if (session.Direction != FileTransferDirection.AndroidToWindows || session.State != FileTransferState.Offered)
            {
                return false;
            }
            if (!_isDeviceAuthorized(session.PeerDeviceId))
            {
                FailSessionLocked(session, "unauthorized", "Device is no longer authorized.");
                return false;
            }

            if (!HasEnoughSpace(destDir, session.TotalBytes, out var avail))
            {
                var msg = avail.HasValue
                    ? $"Insufficient storage ({avail.Value} bytes free, {session.TotalBytes} required)."
                    : "Insufficient storage for incoming file.";
                FailSessionLocked(session, "insufficient_storage", msg);
                _sendControlMessage(session.PeerDeviceId, MessageTypes.FileFailed,
                    new FileFailedPayload(transferId, "insufficient_storage", msg));
                return false;
            }

            Directory.CreateDirectory(destDir);
            session.DestinationDirectory = destDir;
            session.State = FileTransferState.Accepted;
            session.RemoteCompleteTcs = new TaskCompletionSource<FileCompletePayload>(TaskCreationOptions.RunContinuationsAsynchronously);

            var tokenBytes = RandomNumberGenerator.GetBytes(32);
            rawToken = Convert.ToBase64String(tokenBytes)
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            expiresAt = _utcNow().Add(_options.AuthorizationTtl);
            _authorizations[transferId] = new TransferAuthorization
            {
                TransferId = transferId,
                PeerDeviceId = session.PeerDeviceId,
                Direction = FileTransferDirection.AndroidToWindows,
                TokenBytes = Encoding.UTF8.GetBytes(rawToken),
                ExpiresAtUtc = expiresAt
            };
        }

        var acceptPayload = new FileAcceptPayload(transferId, rawToken, expiresAt);
        if (!_sendControlMessage(session.PeerDeviceId, MessageTypes.FileAccept, acceptPayload))
        {
            FailSession(session, "transport_unavailable", "Failed to send transfer acceptance.", notifyPeer: false);
            return false;
        }

        _log?.Invoke($"[Transfer] Accepted incoming '{session.SanitizedFileName}' (id={transferId}).");
        EmitUpdate(session);
        return true;
    }

    public bool RejectIncomingOffer(string transferId, string? reason = null)
    {
        TransferSession? session;
        lock (_lock)
        {
            if (!_sessions.TryGetValue(transferId, out session)) return false;
            if (session.State != FileTransferState.Offered) return false;
            session.State = FileTransferState.Rejected;
            session.ErrorMessage = reason ?? "Rejected by user.";
            ClearActivePeerLocked(session);
            _authorizations.Remove(transferId);
        }

        _sendControlMessage(session.PeerDeviceId, MessageTypes.FileReject,
            new FileRejectPayload(transferId, reason ?? "rejected_by_user"));
        EmitUpdate(session);
        return true;
    }

    public void CancelTransfer(string transferId, string? reason = null)
    {
        TransferSession? session;
        bool shouldNotify = false;
        lock (_lock)
        {
            if (!_sessions.TryGetValue(transferId, out session)) return;
            if (IsTerminal(session.State)) return;
            session.State = FileTransferState.Cancelled;
            session.ErrorCode = "cancelled";
            session.ErrorMessage = reason ?? "Cancelled.";
            RevokeAuthLocked(transferId);
            ClearActivePeerLocked(session);
            shouldNotify = true;
            try { session.Cts.Cancel(); } catch { }
            session.RemoteCompleteTcs?.TrySetCanceled();
            CleanupTempFile(session);
        }

        if (shouldNotify)
        {
            _sendControlMessage(session.PeerDeviceId, MessageTypes.FileCancel,
                new FileCancelPayload(transferId, reason ?? "cancelled"));
        }
        EmitUpdate(session);
    }

    public void CancelAllActive(string reason = "host_stopping")
    {
        List<string> activeIds;
        lock (_lock)
        {
            activeIds = _sessions.Values
                .Where(s => !IsTerminal(s.State))
                .Select(s => s.TransferId)
                .ToList();
        }
        foreach (var id in activeIds)
        {
            CancelTransfer(id, reason);
        }
    }

    public void RevokePeer(string peerDeviceId)
    {
        List<string> peerTransferIds;
        lock (_lock)
        {
            foreach (var auth in _authorizations.Values.Where(a => a.PeerDeviceId == peerDeviceId))
            {
                auth.Revoked = true;
            }
            peerTransferIds = _sessions.Values
                .Where(s => s.PeerDeviceId == peerDeviceId && !IsTerminal(s.State))
                .Select(s => s.TransferId)
                .ToList();
        }
        foreach (var id in peerTransferIds)
        {
            CancelTransfer(id, "device_revoked");
        }
    }

    public void HandleControlMessage(string peerDeviceId, string messageType, JsonElement? payload)
    {
        if (!_isDeviceAuthorized(peerDeviceId))
        {
            return;
        }

        switch (messageType)
        {
            case MessageTypes.FileOffer:
                HandleRemoteOffer(peerDeviceId, payload);
                break;
            case MessageTypes.FileAccept:
                HandleRemoteAccept(peerDeviceId, payload);
                break;
            case MessageTypes.FileReject:
                HandleRemoteReject(peerDeviceId, payload);
                break;
            case MessageTypes.FileProgress:
                HandleRemoteProgress(peerDeviceId, payload);
                break;
            case MessageTypes.FileCancel:
                HandleRemoteCancel(peerDeviceId, payload);
                break;
            case MessageTypes.FileComplete:
                HandleRemoteComplete(peerDeviceId, payload);
                break;
            case MessageTypes.FileFailed:
                HandleRemoteFailed(peerDeviceId, payload);
                break;
        }
    }

    private void HandleRemoteOffer(string peerDeviceId, JsonElement? payload)
    {
        FileOfferPayload? offer;
        try { offer = payload?.Deserialize<FileOfferPayload>(ProtocolJson.Options); }
        catch { return; }

        var check = ProtocolValidator.ValidateFileOffer(offer);
        if (!check.IsValid || offer is null)
        {
            if (offer is not null && ProtocolValidator.ValidateTransferId(offer.TransferId).IsValid)
            {
                _sendControlMessage(peerDeviceId, MessageTypes.FileFailed,
                    new FileFailedPayload(offer.TransferId, "invalid_request", check.ErrorMessage ?? "Invalid file offer."));
            }
            return;
        }

        var sanitizedName = FileNameSanitizer.Sanitize(offer.FileName);
        var session = new TransferSession
        {
            TransferId = offer.TransferId,
            PeerDeviceId = peerDeviceId,
            Direction = FileTransferDirection.AndroidToWindows,
            SanitizedFileName = sanitizedName,
            TotalBytes = offer.FileSizeBytes,
            ExpectedSha256Hex = offer.Sha256Hex?.ToLowerInvariant(),
            State = FileTransferState.Offered,
            BatchId = offer.BatchId,
            BatchIndex = offer.BatchIndex,
            BatchTotalFiles = offer.BatchTotalFiles,
            BatchTotalBytes = offer.BatchTotalBytes
        };

        lock (_lock)
        {
            if (_sessions.ContainsKey(offer.TransferId))
            {
                _sendControlMessage(peerDeviceId, MessageTypes.FileFailed,
                    new FileFailedPayload(offer.TransferId, "duplicate_transfer", "Duplicate transferId."));
                return;
            }
            if (_activePeerTransfer.ContainsKey(peerDeviceId))
            {
                _sendControlMessage(peerDeviceId, MessageTypes.FileReject,
                    new FileRejectPayload(offer.TransferId, "transfer_busy"));
                return;
            }
            _sessions[offer.TransferId] = session;
            _activePeerTransfer[peerDeviceId] = offer.TransferId;
        }

        _log?.Invoke($"[Transfer] Incoming offer '{sanitizedName}' ({offer.FileSizeBytes} bytes) from {peerDeviceId}.");
        EmitUpdate(session);
    }

    private void HandleRemoteAccept(string peerDeviceId, JsonElement? payload)
    {
        FileAcceptPayload? accept;
        try { accept = payload?.Deserialize<FileAcceptPayload>(ProtocolJson.Options); }
        catch { return; }
        if (accept is null || !ProtocolValidator.ValidateTransferId(accept.TransferId).IsValid) return;

        TransferSession? session;
        string rawToken;
        DateTimeOffset expiresAt;

        lock (_lock)
        {
            if (!_sessions.TryGetValue(accept.TransferId, out session)) return;
            if (session.PeerDeviceId != peerDeviceId ||
                session.Direction != FileTransferDirection.WindowsToAndroid ||
                session.State != FileTransferState.Offered)
            {
                return;
            }

            session.State = FileTransferState.Accepted;
            var tokenBytes = RandomNumberGenerator.GetBytes(32);
            rawToken = Convert.ToBase64String(tokenBytes)
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            expiresAt = _utcNow().Add(_options.AuthorizationTtl);
            _authorizations[session.TransferId] = new TransferAuthorization
            {
                TransferId = session.TransferId,
                PeerDeviceId = peerDeviceId,
                Direction = FileTransferDirection.WindowsToAndroid,
                TokenBytes = Encoding.UTF8.GetBytes(rawToken),
                ExpiresAtUtc = expiresAt
            };
        }

        // Send host-authorized download token back to Android so it can open GET /api/files/download/{transferId}
        _sendControlMessage(peerDeviceId, MessageTypes.FileAccept,
            new FileAcceptPayload(session.TransferId, rawToken, expiresAt));
        EmitUpdate(session);
    }

    private void HandleRemoteReject(string peerDeviceId, JsonElement? payload)
    {
        FileRejectPayload? reject;
        try { reject = payload?.Deserialize<FileRejectPayload>(ProtocolJson.Options); }
        catch { return; }
        if (reject is null || !ProtocolValidator.ValidateTransferId(reject.TransferId).IsValid) return;

        TransferSession? session;
        lock (_lock)
        {
            if (!_sessions.TryGetValue(reject.TransferId, out session)) return;
            if (session.PeerDeviceId != peerDeviceId || IsTerminal(session.State)) return;
            session.State = FileTransferState.Rejected;
            session.ErrorMessage = reject.Reason ?? "Rejected by receiver.";
            RevokeAuthLocked(session.TransferId);
            ClearActivePeerLocked(session);
        }
        EmitUpdate(session);
    }

    private void HandleRemoteProgress(string peerDeviceId, JsonElement? payload)
    {
        FileProgressPayload? progress;
        try { progress = payload?.Deserialize<FileProgressPayload>(ProtocolJson.Options); }
        catch { return; }
        if (progress is null || !ProtocolValidator.ValidateTransferId(progress.TransferId).IsValid) return;

        TransferSession? session;
        lock (_lock)
        {
            if (!_sessions.TryGetValue(progress.TransferId, out session)) return;
            if (session.PeerDeviceId != peerDeviceId || IsTerminal(session.State)) return;
            if (session.Direction == FileTransferDirection.AndroidToWindows) return; // Windows measures its own receive progress
            session.BytesTransferred = Math.Clamp(progress.BytesTransferred, 0, Math.Max(0, session.TotalBytes));
            session.SpeedBytesPerSec = Math.Max(0, progress.SpeedBytesPerSec);
            session.EtaSeconds = progress.EtaSeconds;
        }
        EmitUpdate(session);
    }

    private void HandleRemoteCancel(string peerDeviceId, JsonElement? payload)
    {
        FileCancelPayload? cancel;
        try { cancel = payload?.Deserialize<FileCancelPayload>(ProtocolJson.Options); }
        catch { return; }
        if (cancel is null || !ProtocolValidator.ValidateTransferId(cancel.TransferId).IsValid) return;

        TransferSession? session;
        lock (_lock)
        {
            if (!_sessions.TryGetValue(cancel.TransferId, out session)) return;
            if (session.PeerDeviceId != peerDeviceId || IsTerminal(session.State)) return;
            session.State = FileTransferState.Cancelled;
            session.ErrorCode = "cancelled";
            session.ErrorMessage = cancel.Reason ?? "Cancelled by peer.";
            RevokeAuthLocked(session.TransferId);
            ClearActivePeerLocked(session);
            try { session.Cts.Cancel(); } catch { }
            session.RemoteCompleteTcs?.TrySetCanceled();
            CleanupTempFile(session);
        }
        EmitUpdate(session);
    }

    private void HandleRemoteComplete(string peerDeviceId, JsonElement? payload)
    {
        FileCompletePayload? complete;
        try { complete = payload?.Deserialize<FileCompletePayload>(ProtocolJson.Options); }
        catch { return; }

        var check = ProtocolValidator.ValidateFileComplete(complete);
        if (!check.IsValid || complete is null) return;

        TransferSession? session;
        lock (_lock)
        {
            if (!_sessions.TryGetValue(complete.TransferId, out session)) return;
            if (session.PeerDeviceId != peerDeviceId) return;

            if (session.Direction == FileTransferDirection.AndroidToWindows)
            {
                session.ExpectedSha256Hex ??= complete.Sha256Hex.ToLowerInvariant();
                session.RemoteCompleteTcs?.TrySetResult(complete);
                return;
            }

            if (session.Direction == FileTransferDirection.WindowsToAndroid && complete.Verified)
            {
                if (session.State is FileTransferState.Verifying or FileTransferState.Transferring)
                {
                    if (!string.Equals(session.ActualSha256Hex, complete.Sha256Hex, StringComparison.OrdinalIgnoreCase) ||
                        complete.BytesTransferred != session.TotalBytes)
                    {
                        FailSessionLocked(session, "sha256_mismatch", "Peer reported mismatched checksum or size.");
                    }
                    else
                    {
                        session.State = FileTransferState.Completed;
                        session.BytesTransferred = session.TotalBytes;
                        session.EtaSeconds = 0;
                        ClearActivePeerLocked(session);
                    }
                }
            }
        }
        if (session is not null) EmitUpdate(session);
    }

    private void HandleRemoteFailed(string peerDeviceId, JsonElement? payload)
    {
        FileFailedPayload? failed;
        try { failed = payload?.Deserialize<FileFailedPayload>(ProtocolJson.Options); }
        catch { return; }
        if (failed is null || !ProtocolValidator.ValidateTransferId(failed.TransferId).IsValid) return;

        TransferSession? session;
        lock (_lock)
        {
            if (!_sessions.TryGetValue(failed.TransferId, out session)) return;
            if (session.PeerDeviceId != peerDeviceId || IsTerminal(session.State)) return;
            FailSessionLocked(session, failed.Code, failed.Message);
            try { session.Cts.Cancel(); } catch { }
            session.RemoteCompleteTcs?.TrySetException(new InvalidOperationException(failed.Message));
            CleanupTempFile(session);
        }
        EmitUpdate(session);
    }

    public async Task HandleUploadAsync(HttpContext context, string transferId, CancellationToken hostCt)
    {
        if (!TryConsumeAuthorization(context, transferId, FileTransferDirection.AndroidToWindows, out var session, out var errStatus, out var errMsg))
        {
            context.Response.StatusCode = errStatus;
            await context.Response.WriteAsJsonAsync(new { error = errMsg }, hostCt);
            return;
        }

        // Disable Kestrel's default 30 MB body limit for this authenticated streaming route.
        var maxBodyFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (maxBodyFeature is not null && !maxBodyFeature.IsReadOnly)
        {
            maxBodyFeature.MaxRequestBodySize = null;
        }

        var destDir = session!.DestinationDirectory;
        if (!HasEnoughSpace(destDir, session.TotalBytes, out var avail))
        {
            var msg = avail.HasValue
                ? $"Insufficient storage ({avail.Value} bytes free, {session.TotalBytes} required)."
                : "Insufficient storage.";
            FailSession(session, "insufficient_storage", msg, notifyPeer: true);
            context.Response.StatusCode = StatusCodes.Status507InsufficientStorage;
            await context.Response.WriteAsJsonAsync(new { error = msg }, hostCt);
            return;
        }

        var tempPath = Path.Combine(destDir, $".nexus-part-{transferId}");
        lock (_lock)
        {
            session.TempFilePath = tempPath;
            session.State = FileTransferState.Transferring;
        }
        EmitUpdate(session);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(hostCt, context.RequestAborted, session.Cts.Token);
        var ct = linkedCts.Token;
        var buffer = ArrayPool<byte>.Shared.Rent(_options.BufferSizeBytes);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long received = 0;
        var sw = Stopwatch.StartNew();
        long lastProgressMs = 0;

        try
        {
            await using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                _options.BufferSizeBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                while (true)
                {
                    var read = await context.Request.Body.ReadAsync(buffer.AsMemory(0, _options.BufferSizeBytes), ct);
                    if (read == 0) break;

                    received += read;
                    if (received > session.TotalBytes)
                    {
                        FailSession(session, "size_mismatch", "Uploaded bytes exceed declared file size.", notifyPeer: true);
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        return;
                    }

                    hasher.AppendData(buffer, 0, read);
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);

                    var elapsedMs = sw.ElapsedMilliseconds;
                    if (elapsedMs - lastProgressMs >= _options.ProgressIntervalMs || received == session.TotalBytes)
                    {
                        lastProgressMs = elapsedMs;
                        UpdateProgress(session, received, sw.Elapsed, notifyPeer: true);
                    }
                }
                await fs.FlushAsync(ct);
            }

            if (received != session.TotalBytes)
            {
                FailSession(session, "size_mismatch", $"Incomplete upload ({received}/{session.TotalBytes} bytes).", notifyPeer: true);
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var actualSha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
            TaskCompletionSource<FileCompletePayload>? tcs;
            string? expectedSha;
            lock (_lock)
            {
                session.ActualSha256Hex = actualSha256;
                session.State = FileTransferState.Verifying;
                expectedSha = session.ExpectedSha256Hex;
                tcs = session.RemoteCompleteTcs;
            }
            EmitUpdate(session);

            if (expectedSha is null && tcs is not null)
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                waitCts.CancelAfter(_options.UploadVerificationWaitTimeout);
                try
                {
                    var remoteComplete = await tcs.Task.WaitAsync(waitCts.Token);
                    expectedSha = remoteComplete.Sha256Hex.ToLowerInvariant();
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    FailSession(session, "verification_timeout", "Timed out waiting for sender checksum.", notifyPeer: true);
                    context.Response.StatusCode = StatusCodes.Status408RequestTimeout;
                    return;
                }
            }

            if (string.IsNullOrEmpty(expectedSha) || !string.Equals(actualSha256, expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                FailSession(session, "sha256_mismatch", "SHA-256 verification failed; partial file deleted.", notifyPeer: true);
                context.Response.StatusCode = 422;
                await context.Response.WriteAsJsonAsync(new { error = "sha256_mismatch" }, CancellationToken.None);
                return;
            }

            var finalPath = FileNameSanitizer.ResolveUniquePath(destDir, session.SanitizedFileName);
            File.Move(tempPath, finalPath);

            lock (_lock)
            {
                session.TempFilePath = null;
                session.FinalFilePath = finalPath;
                session.BytesTransferred = received;
                session.EtaSeconds = 0;
                session.State = FileTransferState.Completed;
                ClearActivePeerLocked(session);
            }
            EmitUpdate(session);

            _sendControlMessage(session.PeerDeviceId, MessageTypes.FileComplete,
                new FileCompletePayload(transferId, received, actualSha256, Verified: true));

            _log?.Invoke($"[Transfer] Received '{Path.GetFileName(finalPath)}' ({received} bytes, sha256={actualSha256[..12]}...).");
            context.Response.StatusCode = StatusCodes.Status200OK;
            await context.Response.WriteAsJsonAsync(new { status = "completed", sha256Hex = actualSha256 }, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            CleanupTempFile(session);
            lock (_lock)
            {
                if (!IsTerminal(session.State))
                {
                    session.State = FileTransferState.Cancelled;
                    session.ErrorCode = "cancelled";
                    session.ErrorMessage = "Upload cancelled.";
                    ClearActivePeerLocked(session);
                }
            }
            EmitUpdate(session);
            context.Response.StatusCode = 499;
        }
        catch (Exception ex)
        {
            FailSession(session, "io_error", $"Upload failed: {ex.Message}", notifyPeer: true);
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task HandleDownloadAsync(HttpContext context, string transferId, CancellationToken hostCt)
    {
        if (!TryConsumeAuthorization(context, transferId, FileTransferDirection.WindowsToAndroid, out var session, out var errStatus, out var errMsg))
        {
            context.Response.StatusCode = errStatus;
            await context.Response.WriteAsJsonAsync(new { error = errMsg }, hostCt);
            return;
        }

        if (string.IsNullOrEmpty(session!.LocalSourcePath) || !File.Exists(session.LocalSourcePath))
        {
            FailSession(session, "io_error", "Source file is no longer available.", notifyPeer: true);
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        lock (_lock)
        {
            session.State = FileTransferState.Transferring;
        }
        EmitUpdate(session);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(hostCt, context.RequestAborted, session.Cts.Token);
        var ct = linkedCts.Token;
        var buffer = ArrayPool<byte>.Shared.Rent(_options.BufferSizeBytes);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long sent = 0;
        var sw = Stopwatch.StartNew();
        long lastProgressMs = 0;

        try
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "application/octet-stream";
            context.Response.ContentLength = session.TotalBytes;

            await using var fs = new FileStream(
                session.LocalSourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                _options.BufferSizeBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            while (true)
            {
                var read = await fs.ReadAsync(buffer.AsMemory(0, _options.BufferSizeBytes), ct);
                if (read == 0) break;

                hasher.AppendData(buffer, 0, read);
                await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), ct);
                sent += read;

                var elapsedMs = sw.ElapsedMilliseconds;
                if (elapsedMs - lastProgressMs >= _options.ProgressIntervalMs || sent == session.TotalBytes)
                {
                    lastProgressMs = elapsedMs;
                    UpdateProgress(session, sent, sw.Elapsed, notifyPeer: false);
                }
            }
            await context.Response.Body.FlushAsync(ct);

            var sha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
            lock (_lock)
            {
                session.ActualSha256Hex = sha256;
                session.BytesTransferred = sent;
                session.State = FileTransferState.Verifying;
            }
            EmitUpdate(session);

            _sendControlMessage(session.PeerDeviceId, MessageTypes.FileComplete,
                new FileCompletePayload(transferId, sent, sha256, Verified: false));

            _log?.Invoke($"[Transfer] Streamed '{session.SanitizedFileName}' ({sent} bytes, sha256={sha256[..12]}...) to {session.PeerDeviceId}.");
        }
        catch (OperationCanceledException)
        {
            lock (_lock)
            {
                if (!IsTerminal(session.State))
                {
                    session.State = FileTransferState.Cancelled;
                    session.ErrorCode = "cancelled";
                    session.ErrorMessage = "Download cancelled.";
                    ClearActivePeerLocked(session);
                }
            }
            EmitUpdate(session);
        }
        catch (Exception ex)
        {
            FailSession(session, "io_error", $"Download failed: {ex.Message}", notifyPeer: true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private bool TryConsumeAuthorization(
        HttpContext context,
        string transferId,
        FileTransferDirection expectedDirection,
        out TransferSession? session,
        out int errorStatus,
        out string errorMessage)
    {
        session = null;
        var peerId = context.Request.Headers[DeviceIdHeader].FirstOrDefault();
        var token = context.Request.Headers[TransferTokenHeader].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(peerId) || string.IsNullOrWhiteSpace(token))
        {
            errorStatus = StatusCodes.Status401Unauthorized;
            errorMessage = "Missing transfer authorization headers.";
            return false;
        }

        if (!_isDeviceAuthorized(peerId))
        {
            errorStatus = StatusCodes.Status403Forbidden;
            errorMessage = "Device is not trusted or authorized.";
            return false;
        }

        var providedBytes = Encoding.UTF8.GetBytes(token);
        lock (_lock)
        {
            if (!_authorizations.TryGetValue(transferId, out var auth) ||
                !_sessions.TryGetValue(transferId, out session))
            {
                errorStatus = StatusCodes.Status403Forbidden;
                errorMessage = "Unknown transfer authorization.";
                return false;
            }

            if (auth.Revoked || auth.Consumed || auth.Direction != expectedDirection ||
                !string.Equals(auth.PeerDeviceId, peerId, StringComparison.Ordinal) ||
                _utcNow() > auth.ExpiresAtUtc ||
                session.State != FileTransferState.Accepted)
            {
                errorStatus = StatusCodes.Status403Forbidden;
                errorMessage = "Transfer authorization expired, replayed, or invalid for this peer.";
                return false;
            }

            if (providedBytes.Length != auth.TokenBytes.Length ||
                !CryptographicOperations.FixedTimeEquals(providedBytes, auth.TokenBytes))
            {
                errorStatus = StatusCodes.Status403Forbidden;
                errorMessage = "Invalid transfer token.";
                return false;
            }

            auth.Consumed = true;
            errorStatus = StatusCodes.Status200OK;
            errorMessage = string.Empty;
            return true;
        }
    }

    private bool HasEnoughSpace(string directory, long requiredBytes, out long? availableBytes)
    {
        availableBytes = null;
        if (requiredBytes <= 0) return true;
        try
        {
            if (_options.AvailableBytesProvider is not null)
            {
                availableBytes = _options.AvailableBytesProvider(directory);
                return !availableBytes.HasValue || availableBytes.Value >= requiredBytes;
            }
            var root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrEmpty(root)) return true;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return true;
            availableBytes = drive.AvailableFreeSpace;
            return availableBytes.Value >= requiredBytes;
        }
        catch
        {
            return true;
        }
    }

    private void UpdateProgress(TransferSession session, long transferred, TimeSpan elapsed, bool notifyPeer)
    {
        var secs = Math.Max(0.001, elapsed.TotalSeconds);
        var speed = (long)(transferred / secs);
        long? eta = speed > 0 && session.TotalBytes > transferred
            ? (session.TotalBytes - transferred) / speed
            : 0L;

        lock (_lock)
        {
            session.BytesTransferred = transferred;
            session.SpeedBytesPerSec = speed;
            session.EtaSeconds = eta;
        }
        EmitUpdate(session);

        if (notifyPeer)
        {
            _sendControlMessage(session.PeerDeviceId, MessageTypes.FileProgress,
                new FileProgressPayload(session.TransferId, transferred, session.TotalBytes, speed, eta));
        }
    }

    private void FailSession(TransferSession session, string code, string message, bool notifyPeer)
    {
        lock (_lock)
        {
            if (IsTerminal(session.State)) return;
            FailSessionLocked(session, code, message);
            CleanupTempFile(session);
        }
        if (notifyPeer)
        {
            _sendControlMessage(session.PeerDeviceId, MessageTypes.FileFailed,
                new FileFailedPayload(session.TransferId, code, message));
        }
        EmitUpdate(session);
    }

    private void FailSessionLocked(TransferSession session, string code, string message)
    {
        session.State = FileTransferState.Failed;
        session.ErrorCode = code;
        session.ErrorMessage = message;
        RevokeAuthLocked(session.TransferId);
        ClearActivePeerLocked(session);
        try { session.Cts.Cancel(); } catch { }
        session.RemoteCompleteTcs?.TrySetException(new InvalidOperationException(message));
    }

    private void RevokeAuthLocked(string transferId)
    {
        if (_authorizations.TryGetValue(transferId, out var auth))
        {
            auth.Revoked = true;
        }
    }

    private void ClearActivePeerLocked(TransferSession session)
    {
        if (_activePeerTransfer.TryGetValue(session.PeerDeviceId, out var activeId) &&
            activeId == session.TransferId)
        {
            _activePeerTransfer.Remove(session.PeerDeviceId);
        }
    }

    private static void CleanupTempFile(TransferSession session)
    {
        var temp = session.TempFilePath;
        if (!string.IsNullOrEmpty(temp))
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            session.TempFilePath = null;
        }
    }

    private static bool IsTerminal(FileTransferState state) =>
        state is FileTransferState.Completed or FileTransferState.Rejected or FileTransferState.Cancelled or FileTransferState.Failed;

    private void EmitUpdate(TransferSession session) =>
        TransferUpdated?.Invoke(session.ToSnapshot());
}
