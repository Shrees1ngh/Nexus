using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Nexus.Core.Protocol;
using Nexus.Runtime.PcStorage;

namespace Nexus.Host.Transfers;

public sealed class FileTransferOptions
{
    public int BufferSizeBytes { get; init; } = 128 * 1024;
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
    long? BatchTotalBytes = null,
    string? RelativePath = null,
    bool IsDirectory = false,
    bool IsManuallyPaused = false,
    bool WasAccepted = false,
    string? ClipboardAction = null);

internal sealed class TransferAuthorization
{
    public required string TransferId { get; init; }
    public required string PeerDeviceId { get; init; }
    public required FileTransferDirection Direction { get; init; }
    public required byte[] TokenBytes { get; init; }
    public required DateTimeOffset ExpiresAtUtc { get; init; }
    public long AuthorizedOffsetBytes { get; init; }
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
    public string? RelativePath { get; init; }
    public bool IsDirectory { get; init; }
    public StorageGrant? Grant { get; init; }
    public string? LocalSourcePath { get; init; }
    public string? SourceFingerprint { get; init; }
    public FileCollisionPolicy CollisionPolicy { get; init; } = FileCollisionPolicy.Rename;
    public string DestinationDirectory { get; set; } = string.Empty;
    public string? TempFilePath { get; set; }
    public string? FinalFilePath { get; set; }
    public string? ExpectedSha256Hex { get; set; }
    public string? ActualSha256Hex { get; set; }
    public string? ExpectedPartialSha256Hex { get; set; }
    public long ResumeOffsetBytes { get; set; }
    public long BytesTransferred { get; set; }
    public long SpeedBytesPerSec { get; set; }
    public long? EtaSeconds { get; set; }
    public FileTransferState State { get; set; } = FileTransferState.Offered;
    public bool IsManuallyPaused { get; set; }
    public bool WasAccepted { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public string? BatchId { get; init; }
    public int? BatchIndex { get; init; }
    public int? BatchTotalFiles { get; init; }
    public long? BatchTotalBytes { get; init; }
    public string? ClipboardAction { get; init; }
    public CancellationTokenSource Cts { get; set; } = new();
    public TaskCompletionSource<FileCompletePayload>? RemoteCompleteTcs { get; set; }
    public FileCompletePayload? PendingRemoteComplete { get; set; }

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
        BatchTotalBytes,
        RelativePath,
        IsDirectory,
        IsManuallyPaused,
        WasAccepted,
        ClipboardAction);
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
    public const string OffsetHeader = "X-Nexus-Offset";
    private const long CheckpointIntervalBytes = 32L * 1024 * 1024;

    private readonly FileTransferOptions _options;
    private readonly Func<string, string, object, bool> _sendControlMessage;
    private readonly Func<string, bool> _isDeviceAuthorized;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Action<string>? _log;
    private readonly TransferCheckpointStore? _checkpointStore;

    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, TransferSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TransferAuthorization> _authorizations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _activePeerTransfer = new(StringComparer.Ordinal);

    public const long MaxClipboardImageBytes = 25L * 1024 * 1024;
    public event Action<FileTransferSnapshot>? TransferUpdated;

    public FileTransferEngine(
        Func<string, string, object, bool> sendControlMessage,
        Func<string, bool> isDeviceAuthorized,
        FileTransferOptions? options = null,
        Func<DateTimeOffset>? utcNow = null,
        Action<string>? log = null,
        TransferCheckpointStore? checkpointStore = null)
    {
        _sendControlMessage = sendControlMessage;
        _isDeviceAuthorized = isDeviceAuthorized;
        _options = options ?? new FileTransferOptions();
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _log = log;
        _checkpointStore = checkpointStore;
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

    public static string ComputeSourceFingerprint(FileInfo fi) =>
        $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}";

    public (bool Accepted, string? TransferId, string? ErrorMessage) OfferOutgoingFile(
        string peerDeviceId,
        string localFilePath,
        string? batchId = null,
        int? batchIndex = null,
        int? batchTotalFiles = null,
        long? batchTotalBytes = null,
        string? transferId = null,
        string? relativePath = null,
        bool isDirectory = false,
        long resumeFromOffset = 0,
        FileCollisionPolicy collisionPolicy = FileCollisionPolicy.Rename,
        string? expectedFingerprint = null,
        string? clipboardAction = null,
        StorageGrant? grant = null)
    {
        using var sourcePin = grant?.Pin(localFilePath);
        if (grant is not null && sourcePin is null) return (false, null, "Storage access denied.");
        if (!_isDeviceAuthorized(peerDeviceId))
        {
            return (false, null, "Target device is not currently connected or authorized.");
        }

        string? safeRelativePath = null;
        if (!string.IsNullOrWhiteSpace(relativePath) &&
            (!FileNameSanitizer.TrySanitizeRelativePath(relativePath, out safeRelativePath) || safeRelativePath is null))
        {
            return (false, null, "Invalid relative path.");
        }

        long totalBytes = 0;
        string sanitizedName;
        string? fullSourcePath = null;
        string? fingerprint = null;

        if (isDirectory)
        {
            if (safeRelativePath is null)
            {
                return (false, null, "Directory offer requires a relative path.");
            }
            var slash = safeRelativePath.LastIndexOf('/');
            sanitizedName = slash >= 0 ? safeRelativePath[(slash + 1)..] : safeRelativePath;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(localFilePath) || !File.Exists(localFilePath))
            {
                return (false, null, "Selected file does not exist.");
            }

            FileInfo fi;
            try
            {
                fi = new FileInfo(localFilePath);
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return (false, null, "Symbolic links and reparse points cannot be transferred.");
                }
            }
            catch (Exception ex)
            {
                return (false, null, $"Cannot inspect selected file: {ex.Message}");
            }

            totalBytes = fi.Length;
            sanitizedName = FileNameSanitizer.Sanitize(fi.Name);
            fullSourcePath = fi.FullName;
            fingerprint = ComputeSourceFingerprint(fi);

            if (!string.IsNullOrEmpty(expectedFingerprint) &&
                !string.Equals(expectedFingerprint, fingerprint, StringComparison.Ordinal))
            {
                return (false, null, "Source file changed since the transfer was paused or interrupted.");
            }

            if (resumeFromOffset < 0 || resumeFromOffset > totalBytes)
            {
                return (false, null, "Invalid resume offset for source file.");
            }
        }

        var effectiveId = string.IsNullOrWhiteSpace(transferId) ? Guid.NewGuid().ToString("N") : transferId;
        var session = new TransferSession
        {
            TransferId = effectiveId,
            PeerDeviceId = peerDeviceId,
            Direction = FileTransferDirection.WindowsToAndroid,
            SanitizedFileName = sanitizedName,
            TotalBytes = totalBytes,
            RelativePath = safeRelativePath,
            IsDirectory = isDirectory,
            LocalSourcePath = fullSourcePath,
            Grant = grant,
            SourceFingerprint = fingerprint,
            CollisionPolicy = collisionPolicy,
            ResumeOffsetBytes = resumeFromOffset,
            BytesTransferred = resumeFromOffset,
            State = FileTransferState.Offered,
            BatchId = batchId,
            BatchIndex = batchIndex,
            BatchTotalFiles = batchTotalFiles,
            BatchTotalBytes = batchTotalBytes,
            ClipboardAction = clipboardAction
        };

        lock (_lock)
        {
            if (_activePeerTransfer.TryGetValue(peerDeviceId, out var activeId) && activeId != effectiveId)
            {
                return (false, null, "Another file transfer is already active for this device.");
            }
            if (_sessions.TryGetValue(effectiveId, out var prior) && !IsTerminal(prior.State) &&
                prior.State is not (FileTransferState.Paused or FileTransferState.Disconnected or FileTransferState.Interrupted or FileTransferState.Recovering))
            {
                return (false, null, "This transfer is already active.");
            }
            if (grant?.Token.IsCancellationRequested == true) return (false, null, "Storage access denied.");
            _sessions[effectiveId] = session;
            _activePeerTransfer[peerDeviceId] = effectiveId;
        }

        var offer = new FileOfferPayload(
            TransferId: effectiveId,
            FileName: sanitizedName,
            FileSizeBytes: totalBytes,
            MimeType: null,
            Sha256Hex: null,
            BatchId: batchId,
            BatchIndex: batchIndex,
            BatchTotalFiles: batchTotalFiles,
            BatchTotalBytes: batchTotalBytes,
            RelativePath: safeRelativePath,
            IsDirectory: isDirectory,
            SourceFingerprint: fingerprint,
            ResumeFromOffset: resumeFromOffset > 0 ? resumeFromOffset : null,
            CollisionPolicy: collisionPolicy == FileCollisionPolicy.Rename ? null : collisionPolicy,
            ClipboardAction: clipboardAction);

        if (!_sendControlMessage(peerDeviceId, MessageTypes.FileOffer, offer))
        {
            PauseOrDisconnectSession(session, isManualPause: false, "Failed to send file offer to peer.");
            return (false, null, "Failed to send file offer to peer.");
        }

        PersistCheckpoint(session);
        _log?.Invoke($"[Transfer] Offered file ({totalBytes} bytes, offset={resumeFromOffset}) to {peerDeviceId} (id={effectiveId}).");
        EmitUpdate(session);
        return (true, effectiveId, null);
    }

    public bool AcceptIncomingOffer(string transferId, string? destinationDirectory = null)
    {
        TransferSession? session;
        string? rawToken = null;
        DateTimeOffset expiresAt = default;
        long resumeOffset = 0;
        bool skipped = false;
        bool isDir = false;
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

            isDir = session.IsDirectory;
            if (isDir)
            {
                try
                {
                    var created = FileNameSanitizer.EnsureSubdirectorySafe(destDir, session.RelativePath);
                    session.DestinationDirectory = destDir;
                    session.FinalFilePath = created;
                    session.State = FileTransferState.Completed;
                    session.EtaSeconds = 0;
                    ClearActivePeerLocked(session);
                }
                catch (Exception ex)
                {
                    FailSessionLocked(session, "invalid_path", ex.Message);
                    _sendControlMessage(session.PeerDeviceId, MessageTypes.FileFailed,
                        new FileFailedPayload(transferId, "invalid_path", ex.Message));
                    return false;
                }
            }
            else
            {
                try
                {
                    var targetPath = FileNameSanitizer.ResolveDestinationPath(
                        destDir,
                        session.RelativePath,
                        session.SanitizedFileName,
                        session.CollisionPolicy,
                        out skipped);

                    if (skipped)
                    {
                        session.DestinationDirectory = destDir;
                        session.FinalFilePath = targetPath;
                        session.State = FileTransferState.Completed;
                        session.EtaSeconds = 0;
                        ClearActivePeerLocked(session);
                    }
                    else
                    {
                        var tempPath = Path.Combine(destDir, $".nexus-part-{transferId}");
                        var checkpoint = _checkpointStore?.Get(transferId);
                        if (checkpoint is not null &&
                            string.Equals(checkpoint.PeerDeviceId, session.PeerDeviceId, StringComparison.Ordinal) &&
                            checkpoint.TotalBytes == session.TotalBytes &&
                            checkpoint.ConfirmedOffsetBytes > 0 &&
                            checkpoint.ConfirmedOffsetBytes <= session.TotalBytes &&
                            File.Exists(tempPath))
                        {
                            if (string.IsNullOrEmpty(session.SourceFingerprint) ||
                                string.IsNullOrEmpty(checkpoint.SourceFingerprint) ||
                                string.Equals(session.SourceFingerprint, checkpoint.SourceFingerprint, StringComparison.Ordinal))
                            {
                                if (VerifyPartialPrefix(tempPath, checkpoint.ConfirmedOffsetBytes, checkpoint.PartialSha256Hex))
                                {
                                    resumeOffset = checkpoint.ConfirmedOffsetBytes;
                                    session.ExpectedPartialSha256Hex = checkpoint.PartialSha256Hex;
                                }
                                else
                                {
                                    TryDeleteFile(tempPath);
                                    _checkpointStore?.Remove(transferId);
                                    FailSessionLocked(session, "partial_corrupted", "Existing partial file failed integrity verification and was removed.");
                                    _sendControlMessage(session.PeerDeviceId, MessageTypes.FileFailed,
                                        new FileFailedPayload(transferId, "partial_corrupted", "Existing partial file was corrupted."));
                                    return false;
                                }
                            }
                            else
                            {
                                TryDeleteFile(tempPath);
                                _checkpointStore?.Remove(transferId);
                            }
                        }

                        var remainingBytes = Math.Max(0, session.TotalBytes - resumeOffset);
                        if (!HasEnoughSpace(destDir, remainingBytes, out var avail))
                        {
                            var msg = avail.HasValue
                                ? $"Insufficient storage ({avail.Value} bytes free, {remainingBytes} required)."
                                : "Insufficient storage for incoming file.";
                            FailSessionLocked(session, "insufficient_storage", msg);
                            _sendControlMessage(session.PeerDeviceId, MessageTypes.FileFailed,
                                new FileFailedPayload(transferId, "insufficient_storage", msg));
                            return false;
                        }

                        Directory.CreateDirectory(destDir);
                        session.DestinationDirectory = destDir;
                        session.TempFilePath = tempPath;
                        session.ResumeOffsetBytes = resumeOffset;
                        session.BytesTransferred = resumeOffset;
                        session.WasAccepted = true;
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
                            ExpiresAtUtc = expiresAt,
                            AuthorizedOffsetBytes = resumeOffset
                        };
                    }
                }
                catch (Exception ex)
                {
                    FailSessionLocked(session, "invalid_path", ex.Message);
                    _sendControlMessage(session.PeerDeviceId, MessageTypes.FileFailed,
                        new FileFailedPayload(transferId, "invalid_path", ex.Message));
                    return false;
                }
            }
        }

        if (isDir || skipped)
        {
            _sendControlMessage(session.PeerDeviceId, MessageTypes.FileAccept,
                new FileAcceptPayload(transferId, Skipped: skipped ? true : null));
            _checkpointStore?.Remove(transferId);
            EmitUpdate(session);
            return true;
        }

        var acceptPayload = new FileAcceptPayload(
            transferId,
            rawToken,
            expiresAt,
            ResumeOffsetBytes: resumeOffset > 0 ? resumeOffset : null);
        if (!_sendControlMessage(session.PeerDeviceId, MessageTypes.FileAccept, acceptPayload))
        {
            PauseOrDisconnectSession(session, isManualPause: false, "Failed to send transfer acceptance.");
            return false;
        }

        PersistCheckpoint(session);
        _log?.Invoke($"[Transfer] Accepted incoming file (id={transferId}, resumeOffset={resumeOffset}).");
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

    public void PauseTransfer(string transferId, string? reason = null)
    {
        TransferSession? session;
        bool shouldNotify = false;
        lock (_lock)
        {
            if (!_sessions.TryGetValue(transferId, out session)) return;
            if (IsTerminal(session.State) || session.State == FileTransferState.Paused) return;
            session.IsManuallyPaused = true;
            session.State = FileTransferState.Paused;
            session.ErrorCode = "paused";
            session.ErrorMessage = reason ?? "Paused by user.";
            session.SpeedBytesPerSec = 0;
            RevokeAuthLocked(transferId);
            ClearActivePeerLocked(session);
            shouldNotify = true;
            try { session.Cts.Cancel(); } catch { }
            session.RemoteCompleteTcs?.TrySetCanceled();
        }

        if (shouldNotify)
        {
            _sendControlMessage(session.PeerDeviceId, MessageTypes.FilePause,
                new FilePausePayload(transferId, reason ?? "paused_by_user"));
        }
        PersistCheckpoint(session);
        EmitUpdate(session);
    }

    public void HandlePeerDisconnected(string peerDeviceId)
    {
        List<TransferSession> affected;
        lock (_lock)
        {
            affected = _sessions.Values
                .Where(s => s.PeerDeviceId == peerDeviceId &&
                            !IsTerminal(s.State) &&
                            s.State != FileTransferState.Paused &&
                            s.State != FileTransferState.Disconnected)
                .ToList();

            foreach (var session in affected)
            {
                session.IsManuallyPaused = false;
                session.State = FileTransferState.Disconnected;
                session.ErrorCode = "disconnected";
                session.ErrorMessage = "Connection lost. Waiting to recover.";
                session.SpeedBytesPerSec = 0;
                RevokeAuthLocked(session.TransferId);
                ClearActivePeerLocked(session);
                try { session.Cts.Cancel(); } catch { }
                session.RemoteCompleteTcs?.TrySetCanceled();
            }
        }

        foreach (var session in affected)
        {
            PersistCheckpoint(session);
            EmitUpdate(session);
        }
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
            _checkpointStore?.Remove(transferId);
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
            case MessageTypes.FilePause:
                HandleRemotePause(peerDeviceId, payload);
                break;
            case MessageTypes.FileResume:
                HandleRemoteResume(peerDeviceId, payload);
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

        if (offer.ClipboardAction == ClipboardTransferActions.ClipboardImage && offer.FileSizeBytes > MaxClipboardImageBytes)
        {
            _sendControlMessage(peerDeviceId, MessageTypes.FileReject,
                new FileRejectPayload(offer.TransferId, "payload_too_large"));
            return;
        }

        var sanitizedName = FileNameSanitizer.Sanitize(offer.FileName);
        string? safeRelative = null;
        if (offer.RelativePath is not null)
        {
            FileNameSanitizer.TrySanitizeRelativePath(offer.RelativePath, out safeRelative);
        }

        TransferSession session;
        lock (_lock)
        {
            var cp = _checkpointStore?.Get(offer.TransferId);
            if (cp is not null && !string.Equals(cp.PeerDeviceId, peerDeviceId, StringComparison.Ordinal))
            {
                _sendControlMessage(peerDeviceId, MessageTypes.FileFailed,
                    new FileFailedPayload(offer.TransferId, "forbidden", "TransferId belongs to another device."));
                return;
            }
            if (_sessions.TryGetValue(offer.TransferId, out var existing))
            {
                if (existing.PeerDeviceId != peerDeviceId ||
                    existing.State is not (FileTransferState.Paused or FileTransferState.Disconnected or FileTransferState.Interrupted or FileTransferState.Recovering))
                {
                    _sendControlMessage(peerDeviceId, MessageTypes.FileFailed,
                        new FileFailedPayload(offer.TransferId, "duplicate_transfer", "Duplicate transferId."));
                    return;
                }
            }
            if (_activePeerTransfer.TryGetValue(peerDeviceId, out var activeId) && activeId != offer.TransferId)
            {
                _sendControlMessage(peerDeviceId, MessageTypes.FileReject,
                    new FileRejectPayload(offer.TransferId, "transfer_busy"));
                return;
            }
            var wasAccepted = (existing?.WasAccepted == true) ||
                              (cp is not null && string.Equals(cp.PeerDeviceId, peerDeviceId, StringComparison.Ordinal) &&
                               (cp.ConfirmedOffsetBytes > 0 || !string.IsNullOrEmpty(cp.DestinationDirectory)));
            session = new TransferSession
            {
                TransferId = offer.TransferId,
                PeerDeviceId = peerDeviceId,
                Direction = FileTransferDirection.AndroidToWindows,
                SanitizedFileName = sanitizedName,
                TotalBytes = offer.FileSizeBytes,
                RelativePath = safeRelative,
                IsDirectory = offer.IsDirectory,
                SourceFingerprint = offer.SourceFingerprint,
                CollisionPolicy = offer.CollisionPolicy ?? FileCollisionPolicy.Rename,
                ResumeOffsetBytes = offer.ResumeFromOffset ?? 0,
                BytesTransferred = offer.ResumeFromOffset ?? 0,
                DestinationDirectory = existing?.DestinationDirectory ?? cp?.DestinationDirectory ?? string.Empty,
                TempFilePath = existing?.TempFilePath ?? cp?.TempFilePath,
                ExpectedPartialSha256Hex = existing?.ExpectedPartialSha256Hex ?? cp?.PartialSha256Hex,
                ExpectedSha256Hex = offer.Sha256Hex?.ToLowerInvariant(),
                WasAccepted = wasAccepted,
                State = FileTransferState.Offered,
                BatchId = offer.BatchId,
                BatchIndex = offer.BatchIndex,
                BatchTotalFiles = offer.BatchTotalFiles,
                BatchTotalBytes = offer.BatchTotalBytes,
                ClipboardAction = offer.ClipboardAction
            };
            _sessions[offer.TransferId] = session;
            _activePeerTransfer[peerDeviceId] = offer.TransferId;
        }

        _log?.Invoke($"[Transfer] Incoming file offer ({offer.FileSizeBytes} bytes) from {peerDeviceId}.");
        EmitUpdate(session);
    }

    private void HandleRemoteAccept(string peerDeviceId, JsonElement? payload)
    {
        FileAcceptPayload? accept;
        try { accept = payload?.Deserialize<FileAcceptPayload>(ProtocolJson.Options); }
        catch { return; }
        if (accept is null || !ProtocolValidator.ValidateFileAccept(accept).IsValid) return;

        TransferSession? session;
        string? rawToken = null;
        DateTimeOffset expiresAt = default;
        long resumeOffset = accept.ResumeOffsetBytes ?? 0;
        bool completeImmediately = false;

        lock (_lock)
        {
            if (!_sessions.TryGetValue(accept.TransferId, out session)) return;
            if (session.PeerDeviceId != peerDeviceId ||
                session.Direction != FileTransferDirection.WindowsToAndroid ||
                session.State != FileTransferState.Offered || session.Grant?.Token.IsCancellationRequested == true)
            {
                return;
            }

            if (session.IsDirectory || accept.Skipped == true)
            {
                session.State = FileTransferState.Completed;
                session.BytesTransferred = session.TotalBytes;
                session.EtaSeconds = 0;
                ClearActivePeerLocked(session);
                completeImmediately = true;
            }
            else
            {
                if (resumeOffset > session.TotalBytes)
                {
                    FailSessionLocked(session, "invalid_offset", "Receiver requested an invalid resume offset.");
                    return;
                }

                session.ResumeOffsetBytes = resumeOffset;
                session.BytesTransferred = resumeOffset;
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
                    ExpiresAtUtc = expiresAt,
                    AuthorizedOffsetBytes = resumeOffset
                };
            }
        }

        if (completeImmediately)
        {
            _checkpointStore?.Remove(session.TransferId);
            EmitUpdate(session);
            return;
        }

        // Send host-authorized download token back to Android so it can open GET /api/files/download/{transferId}
        _sendControlMessage(peerDeviceId, MessageTypes.FileAccept,
            new FileAcceptPayload(session.TransferId, rawToken, expiresAt, ResumeOffsetBytes: resumeOffset > 0 ? resumeOffset : null));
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
                    if (string.IsNullOrEmpty(session.ActualSha256Hex))
                    {
                        session.PendingRemoteComplete = complete;
                    }
                    else
                    {
                        CompleteOrFailVerifiedDownloadLocked(session, complete);
                    }
                }
            }
        }
        if (session is not null) EmitUpdate(session);
    }

    private void CompleteOrFailVerifiedDownloadLocked(TransferSession session, FileCompletePayload complete)
    {
        if (!string.Equals(session.ActualSha256Hex, complete.Sha256Hex, StringComparison.OrdinalIgnoreCase) ||
            complete.BytesTransferred != session.TotalBytes)
        {
            FailSessionLocked(session, "sha256_mismatch", "Peer reported mismatched checksum or size.");
            return;
        }

        session.State = FileTransferState.Completed;
        session.BytesTransferred = session.TotalBytes;
        session.EtaSeconds = 0;
        ClearActivePeerLocked(session);
        _checkpointStore?.Remove(session.TransferId);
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

    private void HandleRemotePause(string peerDeviceId, JsonElement? payload)
    {
        FilePausePayload? pause;
        try { pause = payload?.Deserialize<FilePausePayload>(ProtocolJson.Options); }
        catch { return; }
        if (pause is null || !ProtocolValidator.ValidateFilePause(pause).IsValid) return;

        TransferSession? session;
        lock (_lock)
        {
            if (!_sessions.TryGetValue(pause.TransferId, out session)) return;
            if (session.PeerDeviceId != peerDeviceId || IsTerminal(session.State)) return;
            session.IsManuallyPaused = true;
            session.State = FileTransferState.Paused;
            session.ErrorCode = "paused";
            session.ErrorMessage = pause.Reason ?? "Paused by peer.";
            session.SpeedBytesPerSec = 0;
            RevokeAuthLocked(session.TransferId);
            ClearActivePeerLocked(session);
            try { session.Cts.Cancel(); } catch { }
            session.RemoteCompleteTcs?.TrySetCanceled();
        }
        PersistCheckpoint(session);
        EmitUpdate(session);
    }

    private void HandleRemoteResume(string peerDeviceId, JsonElement? payload)
    {
        FileResumePayload? resume;
        try { resume = payload?.Deserialize<FileResumePayload>(ProtocolJson.Options); }
        catch { return; }
        if (resume is null || !ProtocolValidator.ValidateFileResume(resume).IsValid) return;

        // Remote peer is signaling readiness to resume; actual resume offer/accept re-issues a fresh single-use token.
        _log?.Invoke($"[Transfer] Received resume signal for {resume.TransferId} from {peerDeviceId}.");
    }

    public async Task HandleUploadAsync(HttpContext context, string transferId, CancellationToken hostCt)
    {
        if (!TryConsumeAuthorization(context, transferId, FileTransferDirection.AndroidToWindows, out var session, out var authOffset, out var errStatus, out var errMsg))
        {
            context.Response.StatusCode = errStatus;
            await context.Response.WriteAsJsonAsync(new { error = errMsg }, hostCt);
            return;
        }

        if (!TryReadRequestedOffset(context, authOffset, out var resumeOffset, out var offsetErr))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = offsetErr }, hostCt);
            return;
        }

        if (context.Request.ContentLength.HasValue &&
            (context.Request.ContentLength.Value < 0 ||
             context.Request.ContentLength.Value > session!.TotalBytes - resumeOffset ||
             (resumeOffset + context.Request.ContentLength.Value) != session.TotalBytes))
        {
            FailSession(session!, "size_mismatch", $"Declared Content-Length ({context.Request.ContentLength.Value}) does not match remaining file size ({session!.TotalBytes - resumeOffset}).", notifyPeer: true);
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "size_mismatch" }, hostCt);
            return;
        }

        // Disable Kestrel's default 30 MB body limit for this authenticated streaming route.
        var maxBodyFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (maxBodyFeature is not null && !maxBodyFeature.IsReadOnly)
        {
            maxBodyFeature.MaxRequestBodySize = null;
        }

        var destDir = session!.DestinationDirectory;
        var remainingRequired = Math.Max(0, session.TotalBytes - resumeOffset);
        if (!HasEnoughSpace(destDir, remainingRequired, out var avail))
        {
            var msg = avail.HasValue
                ? $"Insufficient storage ({avail.Value} bytes free, {remainingRequired} required)."
                : "Insufficient storage.";
            FailSession(session, "insufficient_storage", msg, notifyPeer: true);
            context.Response.StatusCode = StatusCodes.Status507InsufficientStorage;
            await context.Response.WriteAsJsonAsync(new { error = msg }, hostCt);
            return;
        }

        var tempPath = session.TempFilePath ?? Path.Combine(destDir, $".nexus-part-{transferId}");
        lock (_lock)
        {
            session.TempFilePath = tempPath;
            session.ResumeOffsetBytes = resumeOffset;
            session.BytesTransferred = resumeOffset;
            session.Cts = new CancellationTokenSource();
            session.State = FileTransferState.Transferring;
        }
        EmitUpdate(session);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(hostCt, context.RequestAborted, session.Cts.Token);
        var ct = linkedCts.Token;
        var buffer = ArrayPool<byte>.Shared.Rent(_options.BufferSizeBytes);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long received = resumeOffset;
        long bytesAtLastCheckpoint = resumeOffset;
        var sw = Stopwatch.StartNew();
        long lastProgressMs = 0;

        try
        {
            var fileMode = resumeOffset > 0 ? FileMode.Open : FileMode.Create;
            await using (var fs = new FileStream(
                tempPath,
                fileMode,
                FileAccess.ReadWrite,
                FileShare.None,
                _options.BufferSizeBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (resumeOffset > 0)
                {
                    if (fs.Length < resumeOffset)
                    {
                        FailSession(session, "partial_corrupted", "Partial file is shorter than expected resume offset.", notifyPeer: true);
                        context.Response.StatusCode = StatusCodes.Status409Conflict;
                        return;
                    }

                    using var prefixHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    long hashed = 0;
                    while (hashed < resumeOffset)
                    {
                        var toRead = (int)Math.Min(buffer.Length, resumeOffset - hashed);
                        var n = await fs.ReadAsync(buffer.AsMemory(0, toRead), ct);
                        if (n <= 0)
                        {
                            FailSession(session, "partial_corrupted", "Unexpected EOF while verifying partial file.", notifyPeer: true);
                            context.Response.StatusCode = StatusCodes.Status409Conflict;
                            return;
                        }
                        hasher.AppendData(buffer, 0, n);
                        prefixHasher.AppendData(buffer, 0, n);
                        hashed += n;
                    }

                    var actualPrefixSha = Convert.ToHexStringLower(prefixHasher.GetHashAndReset());
                    if (!string.IsNullOrEmpty(session.ExpectedPartialSha256Hex) &&
                        !string.Equals(actualPrefixSha, session.ExpectedPartialSha256Hex, StringComparison.OrdinalIgnoreCase))
                    {
                        FailSession(session, "partial_corrupted", "Partial file checksum mismatch; partial file deleted.", notifyPeer: true);
                        context.Response.StatusCode = 422;
                        return;
                    }

                    fs.SetLength(resumeOffset);
                    fs.Seek(resumeOffset, SeekOrigin.Begin);
                }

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

                    if (received - bytesAtLastCheckpoint >= CheckpointIntervalBytes)
                    {
                        await fs.FlushAsync(ct);
                        bytesAtLastCheckpoint = received;
                        lock (_lock) { session.BytesTransferred = received; }
                        PersistCheckpoint(session, confirmedOffsetOverride: received);
                    }

                    var elapsedMs = sw.ElapsedMilliseconds;
                    if (elapsedMs - lastProgressMs >= _options.ProgressIntervalMs || received == session.TotalBytes)
                    {
                        lastProgressMs = elapsedMs;
                        UpdateProgress(session, received, received - resumeOffset, sw.Elapsed, notifyPeer: true);
                    }
                }
                await fs.FlushAsync(ct);
            }

            if (received != session.TotalBytes)
            {
                if (received > resumeOffset)
                {
                    var partialSha = ComputePartialPrefixSha256(tempPath, received);
                    lock (_lock)
                    {
                        session.BytesTransferred = received;
                        session.ExpectedPartialSha256Hex = partialSha;
                    }
                    PersistCheckpoint(session, confirmedOffsetOverride: received, partialShaOverride: partialSha);
                }
                PauseOrDisconnectSession(session, isManualPause: false, $"Upload interrupted at {received}/{session.TotalBytes} bytes.");
                context.Response.StatusCode = 499;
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

            var finalPath = FileNameSanitizer.ResolveDestinationPath(
                destDir,
                session.RelativePath,
                session.SanitizedFileName,
                session.CollisionPolicy,
                out var skipped);
            if (skipped)
            {
                TryDeleteFile(tempPath);
            }
            else
            {
                File.Move(tempPath, finalPath, overwrite: session.CollisionPolicy == FileCollisionPolicy.Replace);
            }

            lock (_lock)
            {
                session.TempFilePath = null;
                session.FinalFilePath = finalPath;
                session.BytesTransferred = received;
                session.EtaSeconds = 0;
                session.State = FileTransferState.Completed;
                ClearActivePeerLocked(session);
                _checkpointStore?.Remove(transferId);
            }
            EmitUpdate(session);

            _sendControlMessage(session.PeerDeviceId, MessageTypes.FileComplete,
                new FileCompletePayload(transferId, received, actualSha256, Verified: true));

            _log?.Invoke($"[Transfer] Received file ({received} bytes).");
            context.Response.StatusCode = StatusCodes.Status200OK;
            await context.Response.WriteAsJsonAsync(new { status = "completed", sha256Hex = actualSha256 }, CancellationToken.None);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            var isResumablePause = session.State != FileTransferState.Cancelled;
            if (isResumablePause)
            {
                var safeBytes = File.Exists(tempPath) ? Math.Min(received, new FileInfo(tempPath).Length) : 0L;
                var partialSha = safeBytes > 0 ? ComputePartialPrefixSha256(tempPath, safeBytes) : null;
                lock (_lock)
                {
                    session.BytesTransferred = safeBytes;
                    session.ExpectedPartialSha256Hex = partialSha;
                }
                if (session.State != FileTransferState.Paused)
                {
                    PauseOrDisconnectSession(session, isManualPause: false, "Upload interrupted; ready to resume.", partialShaOverride: partialSha);
                }
                else
                {
                    PersistCheckpoint(session, confirmedOffsetOverride: safeBytes, partialShaOverride: partialSha);
                }
            }
            else
            {
                CleanupTempFile(session);
                _checkpointStore?.Remove(transferId);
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
            }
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
        if (!TryConsumeAuthorization(context, transferId, FileTransferDirection.WindowsToAndroid, out var session, out var authOffset, out var errStatus, out var errMsg))
        {
            context.Response.StatusCode = errStatus;
            await context.Response.WriteAsJsonAsync(new { error = errMsg }, hostCt);
            return;
        }

        if (!TryReadRequestedOffset(context, authOffset, out var resumeOffset, out var offsetErr))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = offsetErr }, hostCt);
            return;
        }

        if (context.Request.ContentLength.HasValue &&
            (context.Request.ContentLength.Value < 0 ||
             context.Request.ContentLength.Value > session!.TotalBytes - resumeOffset ||
             (resumeOffset + context.Request.ContentLength.Value) != session.TotalBytes))
        {
            FailSession(session!, "size_mismatch", $"Declared Content-Length ({context.Request.ContentLength.Value}) does not match remaining file size ({session!.TotalBytes - resumeOffset}).", notifyPeer: true);
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "size_mismatch" }, hostCt);
            return;
        }

        using var sourcePin = session!.Grant?.Pin(session.LocalSourcePath);
        if (session.Grant is not null && sourcePin is null)
        {
            CancelTransfer(transferId, "storage_revoked");
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (string.IsNullOrEmpty(session.LocalSourcePath) || !File.Exists(session.LocalSourcePath))
        {
            FailSession(session, "io_error", "Source file is no longer available.", notifyPeer: true);
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var sourceInfo = new FileInfo(session.LocalSourcePath);
        var currentFingerprint = ComputeSourceFingerprint(sourceInfo);
        if (!string.IsNullOrEmpty(session.SourceFingerprint) &&
            !string.Equals(session.SourceFingerprint, currentFingerprint, StringComparison.Ordinal))
        {
            FailSession(session, "source_changed", "Source file was modified before transfer could resume.", notifyPeer: true);
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }

        lock (_lock)
        {
            if (session.Grant?.Token.IsCancellationRequested == true)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            session.ResumeOffsetBytes = resumeOffset;
            session.BytesTransferred = resumeOffset;
            session.Cts = new CancellationTokenSource();
            session.State = FileTransferState.Transferring;
        }
        EmitUpdate(session);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(hostCt, context.RequestAborted, session.Cts.Token,
            session.Grant?.Token ?? CancellationToken.None);
        var ct = linkedCts.Token;
        var buffer = ArrayPool<byte>.Shared.Rent(_options.BufferSizeBytes);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long sent = resumeOffset;
        var sw = Stopwatch.StartNew();
        long lastProgressMs = 0;

        try
        {
            await using var fs = new FileStream(
                session.LocalSourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                _options.BufferSizeBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            if (resumeOffset > 0)
            {
                long hashed = 0;
                while (hashed < resumeOffset)
                {
                    var toRead = (int)Math.Min(buffer.Length, resumeOffset - hashed);
                    var n = await fs.ReadAsync(buffer.AsMemory(0, toRead), ct);
                    if (n <= 0)
                    {
                        FailSession(session, "source_changed", "Source file shrank before resume offset.", notifyPeer: true);
                        context.Response.StatusCode = StatusCodes.Status409Conflict;
                        return;
                    }
                    hasher.AppendData(buffer, 0, n);
                    hashed += n;
                }
                context.Response.StatusCode = StatusCodes.Status206PartialContent;
                context.Response.Headers.ContentRange = $"bytes {resumeOffset}-{session.TotalBytes - 1}/{session.TotalBytes}";
                context.Response.ContentLength = session.TotalBytes - resumeOffset;
            }
            else
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentLength = session.TotalBytes;
            }
            context.Response.ContentType = "application/octet-stream";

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
                    UpdateProgress(session, sent, sent - resumeOffset, sw.Elapsed, notifyPeer: false);
                }
            }
            await context.Response.Body.FlushAsync(ct);

            var sha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
            FileCompletePayload? pendingComplete;
            lock (_lock)
            {
                ct.ThrowIfCancellationRequested();
                session.ActualSha256Hex = sha256;
                session.BytesTransferred = sent;
                session.State = FileTransferState.Verifying;
                pendingComplete = session.PendingRemoteComplete;
                session.PendingRemoteComplete = null;
                if (pendingComplete is not null)
                {
                    CompleteOrFailVerifiedDownloadLocked(session, pendingComplete);
                }
            }
            EmitUpdate(session);

            _sendControlMessage(session.PeerDeviceId, MessageTypes.FileComplete,
                new FileCompletePayload(transferId, sent, sha256, Verified: false));

            _log?.Invoke($"[Transfer] Streamed file ({sent} bytes, offset={resumeOffset}) to {session.PeerDeviceId}.");
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            var isResumable = session.State != FileTransferState.Cancelled;
            if (isResumable)
            {
                if (session.State != FileTransferState.Paused)
                {
                    PauseOrDisconnectSession(session, isManualPause: false, "Download interrupted; ready to resume.");
                }
            }
            else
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
                _checkpointStore?.Remove(transferId);
                EmitUpdate(session);
            }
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

    private static bool TryReadRequestedOffset(HttpContext context, long authorizedOffset, out long offset, out string error)
    {
        offset = authorizedOffset;
        error = string.Empty;
        var raw = context.Request.Headers[OffsetHeader].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }
        if (!long.TryParse(raw, out var parsed) || parsed < 0 || parsed != authorizedOffset)
        {
            error = "Requested offset does not match authorized resume offset.";
            return false;
        }
        offset = parsed;
        return true;
    }

    private bool TryConsumeAuthorization(
        HttpContext context,
        string transferId,
        FileTransferDirection expectedDirection,
        out TransferSession? session,
        out long authorizedOffsetBytes,
        out int errorStatus,
        out string errorMessage)
    {
        session = null;
        authorizedOffsetBytes = 0;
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
            authorizedOffsetBytes = auth.AuthorizedOffsetBytes;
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

    private void UpdateProgress(TransferSession session, long totalTransferred, long deltaSinceResume, TimeSpan elapsed, bool notifyPeer)
    {
        var secs = Math.Max(0.001, elapsed.TotalSeconds);
        var speed = (long)(Math.Max(0, deltaSinceResume) / secs);
        long? eta = speed > 0 && session.TotalBytes > totalTransferred
            ? (session.TotalBytes - totalTransferred) / speed
            : 0L;

        lock (_lock)
        {
            session.BytesTransferred = totalTransferred;
            session.SpeedBytesPerSec = speed;
            session.EtaSeconds = eta;
        }
        EmitUpdate(session);

        if (notifyPeer)
        {
            _sendControlMessage(session.PeerDeviceId, MessageTypes.FileProgress,
                new FileProgressPayload(session.TransferId, totalTransferred, session.TotalBytes, speed, eta));
        }
    }

    private void PauseOrDisconnectSession(TransferSession session, bool isManualPause, string reason, string? partialShaOverride = null)
    {
        lock (_lock)
        {
            if (IsTerminal(session.State)) return;
            session.IsManuallyPaused = isManualPause;
            session.State = isManualPause ? FileTransferState.Paused : FileTransferState.Disconnected;
            session.ErrorCode = isManualPause ? "paused" : "disconnected";
            session.ErrorMessage = reason;
            session.SpeedBytesPerSec = 0;
            RevokeAuthLocked(session.TransferId);
            ClearActivePeerLocked(session);
        }
        PersistCheckpoint(session, partialShaOverride: partialShaOverride);
        EmitUpdate(session);
    }

    private void PersistCheckpoint(TransferSession session, long? confirmedOffsetOverride = null, string? partialShaOverride = null)
    {
        if (_checkpointStore is null || session.Grant is not null) return;
        TransferCheckpoint cp;
        lock (_lock)
        {
            if (IsTerminal(session.State)) return;
            var offset = confirmedOffsetOverride ?? session.BytesTransferred;
            cp = new TransferCheckpoint(
                TransferId: session.TransferId,
                PeerDeviceId: session.PeerDeviceId,
                PeerDeviceName: session.PeerDeviceId,
                Direction: session.Direction,
                FileName: session.SanitizedFileName,
                TotalBytes: session.TotalBytes,
                ConfirmedOffsetBytes: offset,
                State: session.State,
                IsManuallyPaused: session.IsManuallyPaused,
                RelativePath: session.RelativePath,
                IsDirectory: session.IsDirectory,
                SourcePath: session.LocalSourcePath,
                SourceFingerprint: session.SourceFingerprint,
                DestinationDirectory: session.DestinationDirectory,
                TempFilePath: session.TempFilePath,
                PartialSha256Hex: partialShaOverride ?? session.ExpectedPartialSha256Hex,
                CollisionPolicy: session.CollisionPolicy,
                BatchId: session.BatchId,
                BatchIndex: session.BatchIndex,
                BatchTotalFiles: session.BatchTotalFiles,
                BatchTotalBytes: session.BatchTotalBytes,
                LocalSend: session.Direction == FileTransferDirection.WindowsToAndroid);
        }
        _checkpointStore.Upsert(cp);
    }

    private static bool VerifyPartialPrefix(string tempPath, long confirmedBytes, string? expectedPrefixSha256Hex)
    {
        if (confirmedBytes <= 0) return true;
        if (!File.Exists(tempPath)) return false;
        var fi = new FileInfo(tempPath);
        if (fi.Length < confirmedBytes) return false;
        if (string.IsNullOrEmpty(expectedPrefixSha256Hex)) return true;
        var actual = ComputePartialPrefixSha256(tempPath, confirmedBytes);
        return string.Equals(actual, expectedPrefixSha256Hex, StringComparison.OrdinalIgnoreCase);
    }

    private static string? ComputePartialPrefixSha256(string path, long bytesToHash)
    {
        if (bytesToHash <= 0 || !File.Exists(path)) return null;
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 128 * 1024, FileOptions.SequentialScan);
            long remaining = Math.Min(bytesToHash, fs.Length);
            while (remaining > 0)
            {
                var read = fs.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (read <= 0) break;
                hasher.AppendData(buffer, 0, read);
                remaining -= read;
            }
            return Convert.ToHexStringLower(hasher.GetHashAndReset());
        }
        catch
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public int CleanupStalePartialFiles(TimeSpan maxAge, string? receiveDirectory = null)
    {
        var dir = string.IsNullOrWhiteSpace(receiveDirectory) ? _options.DefaultReceiveDirectory : receiveDirectory;
        if (!Directory.Exists(dir)) return 0;

        var activeIds = new HashSet<string>(StringComparer.Ordinal);
        if (_checkpointStore is not null)
        {
            foreach (var cp in _checkpointStore.GetAll())
            {
                activeIds.Add(cp.TransferId);
            }
        }
        lock (_lock)
        {
            foreach (var s in _sessions.Values.Where(x => !IsTerminal(x.State)))
            {
                activeIds.Add(s.TransferId);
            }
        }

        var cutoff = _utcNow() - maxAge;
        var deleted = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, ".nexus-part-*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                var id = name[".nexus-part-".Length..];
                if (activeIds.Contains(id)) continue;
                var info = new FileInfo(file);
                if (info.LastWriteTimeUtc <= cutoff.UtcDateTime)
                {
                    TryDeleteFile(file);
                    deleted++;
                }
            }
        }
        catch
        {
            // Cleanup must never crash host startup.
        }
        return deleted;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private void FailSession(TransferSession session, string code, string message, bool notifyPeer)
    {
        lock (_lock)
        {
            if (IsTerminal(session.State)) return;
            FailSessionLocked(session, code, message);
            CleanupTempFile(session);
            _checkpointStore?.Remove(session.TransferId);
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
