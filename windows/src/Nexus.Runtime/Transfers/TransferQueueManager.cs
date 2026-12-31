using System.Security;
using Nexus.Core.Protocol;
using Nexus.Runtime.PcStorage;

namespace Nexus.Host.Transfers;

public sealed record QueuedTransferView(
    string QueueId,
    string? EngineTransferId,
    string PeerDeviceId,
    string PeerDeviceName,
    FileTransferDirection Direction,
    string FileName,
    long TotalBytes,
    long BytesTransferred,
    long SmoothedSpeedBytesPerSec,
    long? EtaSeconds,
    FileTransferState State,
    int QueuePosition,
    int TotalInBatch,
    string? BatchId,
    string? SourceFilePath,
    string? FinalFilePath,
    string? ErrorCode,
    string? ErrorMessage,
    string? RelativePath = null,
    bool IsDirectory = false,
    bool IsManuallyPaused = false,
    int RecoveryAttempt = 0);

public sealed record TransferBatchSummary(
    int TotalFiles,
    int CompletedFiles,
    int ActiveOrQueuedFiles,
    long BytesTransferred,
    long TotalBytes,
    double Percent,
    long SmoothedSpeedBytesPerSec,
    long? EtaSeconds,
    string? CurrentBatchId);

/// <summary>
/// Centralized, concurrency-safe sequential transfer queue wrapping <see cref="FileTransferEngine"/>.
/// Supports multi-file batches, smoothed EMA speed, individual/batch cancellation, retry,
/// per-device opt-in auto-accept (disabled by default), and persistent transfer history.
/// </summary>
public sealed class TransferQueueManager
{
    private sealed class QueueItem
    {
        public required string QueueId { get; init; }
        public string? EngineTransferId { get; set; }
        public required string PeerDeviceId { get; init; }
        public required string PeerDeviceName { get; init; }
        public required FileTransferDirection Direction { get; init; }
        public required string FileName { get; init; }
        public required long TotalBytes { get; init; }
        public long BytesTransferred { get; set; }
        public double SmoothedSpeed { get; set; }
        public long? EtaSeconds { get; set; }
        public FileTransferState State { get; set; } = FileTransferState.Queued;
        public string? BatchId { get; init; }
        public int QueuePosition { get; set; }
        public int TotalInBatch { get; set; }
        public long BatchTotalBytes { get; set; }
        public StorageGrant? Grant { get; init; }
        public string? SourceFilePath { get; init; }
        public string? RelativePath { get; init; }
        public bool IsDirectory { get; init; }
        public string? SourceFingerprint { get; set; }
        public FileCollisionPolicy CollisionPolicy { get; init; } = FileCollisionPolicy.Rename;
        public string? ClipboardAction { get; init; }
        public bool IsManuallyPaused { get; set; }
        public int RecoveryAttempt { get; set; }
        public string? FinalFilePath { get; set; }
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }

        public QueuedTransferView ToView() => new(
            QueueId,
            EngineTransferId,
            PeerDeviceId,
            PeerDeviceName,
            Direction,
            FileName,
            TotalBytes,
            BytesTransferred,
            (long)Math.Round(SmoothedSpeed),
            EtaSeconds,
            State,
            QueuePosition,
            TotalInBatch,
            BatchId,
            SourceFilePath,
            FinalFilePath,
            ErrorCode,
            ErrorMessage,
            RelativePath,
            IsDirectory,
            IsManuallyPaused,
            RecoveryAttempt);
    }

    public const int MaxRecoveryAttempts = 5;

    private readonly FileTransferEngine _engine;
    private readonly TransferHistoryStore _historyStore;
    private readonly TransferCheckpointStore? _checkpointStore;
    private readonly Func<string, string> _resolvePeerName;
    private readonly Func<string> _getDefaultReceiveDir;
    private readonly object _lock = new();
    private readonly List<QueueItem> _items = [];
    private readonly HashSet<string> _autoAcceptDeviceIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _rejectedBatchIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _acceptedBatchDestinations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, QueueItem> _inFlightOffers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _recoveryCtsByPeer = new(StringComparer.Ordinal);

    private readonly Func<string, bool> _isClipboardAutoReceiveEnabled;
    public event Action? QueueChanged;

    public TransferQueueManager(
        FileTransferEngine engine,
        TransferHistoryStore historyStore,
        Func<string, string>? resolvePeerName = null,
        Func<string>? getDefaultReceiveDir = null,
        TransferCheckpointStore? checkpointStore = null,
        Func<string, bool>? isClipboardAutoReceiveEnabled = null)
    {
        _engine = engine;
        _historyStore = historyStore;
        _checkpointStore = checkpointStore;
        _resolvePeerName = resolvePeerName ?? (id => id);
        _getDefaultReceiveDir = getDefaultReceiveDir ?? (() => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "Nexus"));
        _isClipboardAutoReceiveEnabled = isClipboardAutoReceiveEnabled ?? (_ => false);

        RestoreCheckpoints();
        _engine.TransferUpdated += OnEngineTransferUpdated;
    }

    private void RestoreCheckpoints()
    {
        if (_checkpointStore is null) return;
        foreach (var cp in _checkpointStore.GetAll())
        {
            if (cp.Direction != FileTransferDirection.WindowsToAndroid) continue;
            _items.Insert(0, new QueueItem
            {
                QueueId = cp.TransferId,
                EngineTransferId = cp.TransferId,
                PeerDeviceId = cp.PeerDeviceId,
                PeerDeviceName = _resolvePeerName(cp.PeerDeviceId),
                Direction = cp.Direction,
                FileName = cp.FileName,
                TotalBytes = cp.TotalBytes,
                BytesTransferred = cp.ConfirmedOffsetBytes,
                // Legacy checkpoints do not distinguish Windows sends from Android pulls.
                // Require a local resume action for these after upgrade.
                State = cp.IsManuallyPaused || !cp.LocalSend ? FileTransferState.Paused : FileTransferState.Disconnected,
                BatchId = cp.BatchId,
                QueuePosition = cp.BatchIndex ?? 1,
                TotalInBatch = cp.BatchTotalFiles ?? 1,
                BatchTotalBytes = cp.BatchTotalBytes ?? cp.TotalBytes,
                SourceFilePath = cp.SourcePath,
                RelativePath = cp.RelativePath,
                IsDirectory = cp.IsDirectory,
                SourceFingerprint = cp.SourceFingerprint,
                CollisionPolicy = cp.CollisionPolicy,
                IsManuallyPaused = cp.IsManuallyPaused || !cp.LocalSend,
                RecoveryAttempt = cp.RetryCount,
                ErrorMessage = cp.IsManuallyPaused || !cp.LocalSend ? "Paused." : "Interrupted; will resume when device reconnects."
            });
        }
    }

    public bool IsAutoAcceptEnabledForDevice(string deviceId)
    {
        lock (_lock)
        {
            return _autoAcceptDeviceIds.Contains(deviceId);
        }
    }

    public void SetAutoAcceptForDevice(string deviceId, bool enabled)
    {
        bool changed;
        lock (_lock)
        {
            changed = enabled ? _autoAcceptDeviceIds.Add(deviceId) : _autoAcceptDeviceIds.Remove(deviceId);
        }
        if (changed) QueueChanged?.Invoke();
    }

    public IReadOnlyList<QueuedTransferView> GetQueueItems()
    {
        lock (_lock)
        {
            return _items.Select(i => i.ToView()).ToList();
        }
    }

    public IReadOnlyList<TransferHistoryEntry> GetHistory() => _historyStore.GetEntries();

    public void ClearHistory()
    {
        _historyStore.Clear();
        QueueChanged?.Invoke();
    }

    public TransferBatchSummary GetBatchSummary()
    {
        lock (_lock)
        {
            if (_items.Count == 0)
            {
                return new TransferBatchSummary(0, 0, 0, 0, 0, 0, 0, null, null);
            }

            var activeItems = _items.Where(i => !IsTerminal(i.State)).ToList();
            var targetBatchId = activeItems.FirstOrDefault()?.BatchId ?? _items.First().BatchId;
            var scope = targetBatchId is not null
                ? _items.Where(i => i.BatchId == targetBatchId).ToList()
                : _items.ToList();

            var totalFiles = Math.Max(scope.Count, scope.Max(i => i.TotalInBatch));
            var completed = scope.Count(i => i.State == FileTransferState.Completed);
            var activeCount = scope.Count(i => !IsTerminal(i.State));
            var totalBytes = Math.Max(scope.Sum(i => i.TotalBytes), scope.Max(i => i.BatchTotalBytes));
            var transferred = scope.Sum(i => i.State == FileTransferState.Completed ? i.TotalBytes : i.BytesTransferred);
            var currentActive = scope.FirstOrDefault(i => i.State is FileTransferState.Transferring or FileTransferState.Verifying);
            var speed = currentActive is not null ? (long)Math.Round(currentActive.SmoothedSpeed) : 0L;
            long? eta = speed > 0 && totalBytes > transferred ? (totalBytes - transferred) / speed : null;
            var pct = totalBytes > 0 ? Math.Clamp(transferred * 100.0 / totalBytes, 0.0, 100.0) : (completed == totalFiles && totalFiles > 0 ? 100.0 : 0.0);

            return new TransferBatchSummary(totalFiles, completed, activeCount, transferred, totalBytes, pct, speed, eta, targetBatchId);
        }
    }

    public bool EnqueueClipboardImage(string peerDeviceId, string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath)) return false;
        var fi = new FileInfo(imagePath);
        if (fi.Length <= 0 || fi.Length > FileTransferEngine.MaxClipboardImageBytes) return false;
        var queueId = Guid.NewGuid().ToString("N");
        var peerName = _resolvePeerName(peerDeviceId);
        lock (_lock)
        {
            _items.Insert(0, new QueueItem
            {
                QueueId = queueId,
                PeerDeviceId = peerDeviceId,
                PeerDeviceName = peerName,
                Direction = FileTransferDirection.WindowsToAndroid,
                FileName = fi.Name,
                TotalBytes = fi.Length,
                BatchId = Guid.NewGuid().ToString("N"),
                QueuePosition = 1,
                TotalInBatch = 1,
                BatchTotalBytes = fi.Length,
                SourceFilePath = fi.FullName,
                SourceFingerprint = FileTransferEngine.ComputeSourceFingerprint(fi),
                ClipboardAction = ClipboardTransferActions.ClipboardImage
            });
        }
        QueueChanged?.Invoke();
        PumpNextForPeer(peerDeviceId);
        return true;
    }

    public (int QueuedCount, List<string> Errors) EnqueueOutgoingFiles(
        string peerDeviceId,
        IReadOnlyList<string> filePaths,
        FileCollisionPolicy collisionPolicy = FileCollisionPolicy.Rename,
        string? requestedBatchId = null,
        int maxItems = int.MaxValue,
        StorageGrant? grant = null)
    {
        var errors = new List<string>();
        if (maxItems < 1)
        {
            errors.Add("The download item limit must be at least one.");
            return (0, errors);
        }
        var validEntries = new List<(string? Path, string Name, long Size, string? RelativePath, bool IsDirectory, string? Fingerprint)>();

        foreach (var path in filePaths)
        {
            if (validEntries.Count >= maxItems)
            {
                errors.Add($"The download exceeded the {maxItems}-item limit.");
                break;
            }
            if (string.IsNullOrWhiteSpace(path))
            {
                errors.Add("Missing path.");
                continue;
            }
            using var pin = grant?.Pin(path);
            if (grant is not null && pin is null) return (0, ["Storage access denied."]);
            if (Directory.Exists(path))
            {
                CollectFolderEntries(path, errors, validEntries, maxItems, grant);
                continue;
            }
            if (!File.Exists(path))
            {
                errors.Add($"Missing file: {path}");
                continue;
            }
            try
            {
                var fi = new FileInfo(path);
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    errors.Add($"{fi.Name}: Symbolic links cannot be transferred.");
                    continue;
                }
                validEntries.Add((fi.FullName, FileNameSanitizer.Sanitize(fi.Name), fi.Length, null, false, FileTransferEngine.ComputeSourceFingerprint(fi)));
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(path)}: {ex.Message}");
            }
        }

        return EnqueuePreparedEntries(peerDeviceId, validEntries, collisionPolicy, errors, requestedBatchId, grant);
    }

    public (int QueuedCount, List<string> Errors) EnqueueOutgoingFolder(
        string peerDeviceId,
        string folderPath,
        FileCollisionPolicy collisionPolicy = FileCollisionPolicy.Rename)
    {
        var errors = new List<string>();
        var validEntries = new List<(string? Path, string Name, long Size, string? RelativePath, bool IsDirectory, string? Fingerprint)>();
        CollectFolderEntries(folderPath, errors, validEntries);
        return EnqueuePreparedEntries(peerDeviceId, validEntries, collisionPolicy, errors);
    }

    private static void CollectFolderEntries(
        string folderPath,
        List<string> errors,
        List<(string? Path, string Name, long Size, string? RelativePath, bool IsDirectory, string? Fingerprint)> output,
        int maxItems = int.MaxValue,
        StorageGrant? grant = null)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            errors.Add($"Missing folder: {folderPath}");
            return;
        }

        var rootInfo = new DirectoryInfo(folderPath);
        if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            errors.Add($"{rootInfo.Name}: Symbolic link folders cannot be transferred.");
            return;
        }

        var rootName = FileNameSanitizer.Sanitize(rootInfo.Name);
        var stack = new Stack<(DirectoryInfo Dir, string RelPrefix)>();
        stack.Push((rootInfo, rootName));

        while (stack.Count > 0)
        {
            var (currentDir, relPrefix) = stack.Pop();
            if (grant?.Token.IsCancellationRequested == true) return;
            using var directoryPin = grant?.Pin(currentDir.FullName);
            if (grant is not null && directoryPin is null) continue;
            var hasEntries = false;
            try
            {
                foreach (var entryPath in Directory.EnumerateFileSystemEntries(currentDir.FullName))
                {
                    if (grant?.Token.IsCancellationRequested == true) return;
                    using var childPin = grant?.Pin(entryPath);
                    if (grant is not null && childPin is null) continue;
                    hasEntries = true;
                    var name = Path.GetFileName(entryPath);
                    var attributes = File.GetAttributes(entryPath);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        errors.Add($"{name}: Skipped symbolic link or junction.");
                        continue;
                    }

                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        var subRel = $"{relPrefix}/{FileNameSanitizer.Sanitize(name)}";
                        if (!FileNameSanitizer.TrySanitizeRelativePath(subRel, out _))
                        {
                            errors.Add($"{name}: Nested path exceeds maximum depth or length.");
                            continue;
                        }
                        if (output.Count + stack.Count >= maxItems)
                        {
                            errors.Add($"The download exceeded the {maxItems}-item limit.");
                            return;
                        }
                        stack.Push((new DirectoryInfo(entryPath), subRel));
                        continue;
                    }

                    if (output.Count >= maxItems)
                    {
                        errors.Add($"The download exceeded the {maxItems}-item limit.");
                        return;
                    }
                    var fileRel = $"{relPrefix}/{FileNameSanitizer.Sanitize(name)}";
                    if (!FileNameSanitizer.TrySanitizeRelativePath(fileRel, out var safeFileRel) || safeFileRel is null)
                    {
                        errors.Add($"{name}: Path exceeds maximum depth or length.");
                        continue;
                    }
                    var file = new FileInfo(entryPath);
                    output.Add((file.FullName, FileNameSanitizer.Sanitize(name), file.Length, safeFileRel, false, FileTransferEngine.ComputeSourceFingerprint(file)));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                errors.Add($"{relPrefix}: {ex.Message}");
                continue;
            }

            if (!hasEntries)
            {
                if (output.Count >= maxItems)
                {
                    errors.Add($"The download exceeded the {maxItems}-item limit.");
                    return;
                }
                if (FileNameSanitizer.TrySanitizeRelativePath(relPrefix, out var safeDirRel) && safeDirRel is not null)
                    output.Add((grant is null ? null : currentDir.FullName, FileNameSanitizer.Sanitize(currentDir.Name), 0, safeDirRel, true, null));
            }
        }
    }

    private (int QueuedCount, List<string> Errors) EnqueuePreparedEntries(
        string peerDeviceId,
        List<(string? Path, string Name, long Size, string? RelativePath, bool IsDirectory, string? Fingerprint)> validEntries,
        FileCollisionPolicy collisionPolicy,
        List<string> errors,
        string? requestedBatchId = null,
        StorageGrant? grant = null)
    {
        if (validEntries.Count == 0) return (0, errors);

        var batchId = requestedBatchId ?? Guid.NewGuid().ToString("N")[..12];
        var batchTotalBytes = validEntries.Sum(f => f.Size);
        var peerName = _resolvePeerName(peerDeviceId);

        lock (_lock)
        {
            if (grant?.Token.IsCancellationRequested == true) return (0, ["Storage access denied."]);
            for (var i = 0; i < validEntries.Count; i++)
            {
                var (fullPath, name, size, relPath, isDir, fingerprint) = validEntries[i];
                var qId = Guid.NewGuid().ToString("N");
                var item = new QueueItem
                {
                    QueueId = qId,
                    EngineTransferId = qId,
                    PeerDeviceId = peerDeviceId,
                    PeerDeviceName = peerName,
                    Direction = FileTransferDirection.WindowsToAndroid,
                    FileName = name,
                    TotalBytes = size,
                    State = FileTransferState.Queued,
                    BatchId = batchId,
                    QueuePosition = i + 1,
                    TotalInBatch = validEntries.Count,
                    BatchTotalBytes = batchTotalBytes,
                    SourceFilePath = fullPath,
                    Grant = grant,
                    RelativePath = relPath,
                    IsDirectory = isDir,
                    SourceFingerprint = fingerprint,
                    CollisionPolicy = collisionPolicy
                };
                _items.Insert(0, item);
            }
        }

        PumpNextForPeer(peerDeviceId);
        QueueChanged?.Invoke();
        return (validEntries.Count, errors);
    }

    public bool PauseItem(string idOrTransferId)
    {
        string? engineId = null;
        string? peerId = null;
        bool pausedQueued = false;

        lock (_lock)
        {
            var item = _items.FirstOrDefault(i => i.QueueId == idOrTransferId || i.EngineTransferId == idOrTransferId);
            if (item is null || IsTerminal(item.State) || item.State == FileTransferState.Paused) return false;

            if (item.State == FileTransferState.Queued)
            {
                item.IsManuallyPaused = true;
                item.State = FileTransferState.Paused;
                item.ErrorCode = "paused";
                item.ErrorMessage = "Paused by user.";
                item.SmoothedSpeed = 0;
                pausedQueued = true;
                peerId = item.PeerDeviceId;
                if (item.Grant is null) _checkpointStore?.Upsert(new TransferCheckpoint(
                    TransferId: item.EngineTransferId ?? item.QueueId,
                    PeerDeviceId: item.PeerDeviceId,
                    PeerDeviceName: item.PeerDeviceName,
                    Direction: item.Direction,
                    FileName: item.FileName,
                    TotalBytes: item.TotalBytes,
                    ConfirmedOffsetBytes: item.BytesTransferred,
                    State: FileTransferState.Paused,
                    IsManuallyPaused: true,
                    RelativePath: item.RelativePath,
                    IsDirectory: item.IsDirectory,
                    SourcePath: item.SourceFilePath,
                    SourceFingerprint: item.SourceFingerprint,
                    CollisionPolicy: item.CollisionPolicy,
                    BatchId: item.BatchId,
                    BatchIndex: item.QueuePosition,
                    BatchTotalFiles: item.TotalInBatch,
                    BatchTotalBytes: item.BatchTotalBytes, LocalSend: true));
            }
            else
            {
                engineId = item.EngineTransferId;
                item.IsManuallyPaused = true;
            }
        }

        if (pausedQueued)
        {
            QueueChanged?.Invoke();
            if (peerId is not null) PumpNextForPeer(peerId);
            return true;
        }

        if (engineId is not null)
        {
            _engine.PauseTransfer(engineId, "paused_by_user");
            return true;
        }
        return false;
    }

    public bool ResumeItem(string idOrTransferId)
    {
        string? peerId = null;
        lock (_lock)
        {
            var item = _items.FirstOrDefault(i => i.QueueId == idOrTransferId || i.EngineTransferId == idOrTransferId);
            if (item is null || item.Direction != FileTransferDirection.WindowsToAndroid) return false;
            if (item.State is not (FileTransferState.Paused or FileTransferState.Disconnected or FileTransferState.Interrupted or FileTransferState.Recovering))
            {
                return false;
            }
            using var pin = item.Grant?.Pin(item.SourceFilePath);
            if (item.Grant is not null && pin is null) return false;
            if (!item.IsDirectory && !string.IsNullOrEmpty(item.SourceFingerprint) && !string.IsNullOrEmpty(item.SourceFilePath))
            {
                if (!File.Exists(item.SourceFilePath) ||
                    !string.Equals(
                        FileTransferEngine.ComputeSourceFingerprint(new FileInfo(item.SourceFilePath)),
                        item.SourceFingerprint,
                        StringComparison.Ordinal))
                {
                    item.IsManuallyPaused = false;
                    item.State = FileTransferState.Failed;
                    item.ErrorCode = "source_changed";
                    item.ErrorMessage = "Source file was modified or removed while paused.";
                    _checkpointStore?.Remove(item.EngineTransferId ?? item.QueueId);
                    RecordHistory(item);
                    QueueChanged?.Invoke();
                    return false;
                }
            }
            item.IsManuallyPaused = false;
            item.State = FileTransferState.Queued;
            item.ErrorCode = null;
            item.ErrorMessage = null;
            peerId = item.PeerDeviceId;
        }

        QueueChanged?.Invoke();
        if (peerId is not null) PumpNextForPeer(peerId);
        return true;
    }

    public void OnPeerDisconnected(string peerDeviceId)
    {
        lock (_lock)
        {
            if (_recoveryCtsByPeer.TryGetValue(peerDeviceId, out var cts))
            {
                try { cts.Cancel(); cts.Dispose(); } catch { }
                _recoveryCtsByPeer.Remove(peerDeviceId);
            }
        }
        _engine.HandlePeerDisconnected(peerDeviceId);
        QueueChanged?.Invoke();
    }

    public void OnPeerConnected(string peerDeviceId)
    {
        CancellationTokenSource cts;
        bool hasRecoverable;
        lock (_lock)
        {
            hasRecoverable = _items.Any(i =>
                i.PeerDeviceId == peerDeviceId &&
                i.Direction == FileTransferDirection.WindowsToAndroid &&
                !i.IsManuallyPaused &&
                i.State is FileTransferState.Disconnected or FileTransferState.Interrupted or FileTransferState.Queued);

            if (!hasRecoverable) return;

            if (_recoveryCtsByPeer.TryGetValue(peerDeviceId, out var prev))
            {
                try { prev.Cancel(); prev.Dispose(); } catch { }
            }
            cts = new CancellationTokenSource();
            _recoveryCtsByPeer[peerDeviceId] = cts;
        }

        _ = Task.Run(() => RecoverPeerTransfersAsync(peerDeviceId, cts.Token));
    }

    private async Task RecoverPeerTransfersAsync(string peerDeviceId, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= MaxRecoveryAttempts && !ct.IsCancellationRequested; attempt++)
        {
            List<QueueItem> toRecover;
            lock (_lock)
            {
                toRecover = _items.Where(i =>
                    i.PeerDeviceId == peerDeviceId &&
                    i.Direction == FileTransferDirection.WindowsToAndroid &&
                    !i.IsManuallyPaused &&
                    i.State is FileTransferState.Disconnected or FileTransferState.Interrupted)
                    .ToList();

                foreach (var item in toRecover)
                {
                    item.RecoveryAttempt = attempt;
                    item.State = FileTransferState.Recovering;
                    item.ErrorMessage = $"Recovering (attempt {attempt}/{MaxRecoveryAttempts})…";
                }
            }

            if (toRecover.Count == 0)
            {
                PumpNextForPeer(peerDeviceId);
                return;
            }

            QueueChanged?.Invoke();

            var delayMs = Math.Min(16_000, 1_000 * (1 << (attempt - 1)));
            try { await Task.Delay(delayMs, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            lock (_lock)
            {
                foreach (var item in toRecover)
                {
                    if (item.State == FileTransferState.Recovering && !item.IsManuallyPaused)
                    {
                        item.State = FileTransferState.Queued;
                    }
                }
            }

            PumpNextForPeer(peerDeviceId);

            // Give the active transfer a moment to start; if none remain Disconnected/Recovering, exit recovery loop.
            try { await Task.Delay(500, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            lock (_lock)
            {
                var stillPending = _items.Any(i =>
                    i.PeerDeviceId == peerDeviceId &&
                    i.Direction == FileTransferDirection.WindowsToAndroid &&
                    !i.IsManuallyPaused &&
                    i.State is FileTransferState.Disconnected or FileTransferState.Interrupted or FileTransferState.Recovering);
                if (!stillPending) return;
            }
        }
    }

    public bool RemoveQueuedItem(string queueId)
    {
        bool removed;
        lock (_lock)
        {
            var idx = _items.FindIndex(i => i.QueueId == queueId && (i.State == FileTransferState.Queued || IsTerminal(i.State)));
            removed = idx >= 0;
            if (removed) _items.RemoveAt(idx);
        }
        if (removed) QueueChanged?.Invoke();
        return removed;
    }

    public void RevokeStorage(StorageGrant grant)
    {
        grant.Revoke();
        List<string> ids;
        lock (_lock)
            ids = _items.Where(i => i.Grant == grant && !IsTerminal(i.State)).Select(i => i.QueueId).ToList();
        foreach (var id in ids)
        {
            CancelItem(id);
            _engine.CancelTransfer(id, "storage_revoked");
        }
    }

    public void CancelItem(string idOrTransferId)
    {
        string? engineId = null;
        string? peerId = null;
        QueueItem? queuedOnly = null;

        lock (_lock)
        {
            var item = _items.FirstOrDefault(i => i.QueueId == idOrTransferId || i.EngineTransferId == idOrTransferId);
            if (item is null || IsTerminal(item.State)) return;

            if (item.State is FileTransferState.Queued or FileTransferState.Paused or FileTransferState.Disconnected or FileTransferState.Interrupted or FileTransferState.Recovering || item.EngineTransferId is null)
            {
                item.State = FileTransferState.Cancelled;
                item.IsManuallyPaused = false;
                item.ErrorCode = "cancelled";
                item.ErrorMessage = "Cancelled by user.";
                queuedOnly = item;
                peerId = item.PeerDeviceId;
                _checkpointStore?.Remove(item.EngineTransferId ?? item.QueueId);
            }
            else
            {
                engineId = item.EngineTransferId;
            }
        }

        if (queuedOnly is not null)
        {
            RecordHistory(queuedOnly);
            QueueChanged?.Invoke();
            if (peerId is not null) PumpNextForPeer(peerId);
            return;
        }

        if (engineId is not null)
        {
            _engine.CancelTransfer(engineId, "cancelled_by_user");
        }
    }

    public void CancelAll()
    {
        List<string> activeEngineIds;
        List<QueueItem> cancelledQueued;
        lock (_lock)
        {
            cancelledQueued = _items.Where(i => i.State is FileTransferState.Queued or FileTransferState.Paused or FileTransferState.Disconnected or FileTransferState.Interrupted or FileTransferState.Recovering).ToList();
            foreach (var q in cancelledQueued)
            {
                q.State = FileTransferState.Cancelled;
                q.IsManuallyPaused = false;
                q.ErrorCode = "cancelled";
                q.ErrorMessage = "Cancelled all transfers.";
                _checkpointStore?.Remove(q.EngineTransferId ?? q.QueueId);
            }
            activeEngineIds = _items
                .Where(i => !IsTerminal(i.State) && i.EngineTransferId is not null)
                .Select(i => i.EngineTransferId!)
                .ToList();
        }

        foreach (var q in cancelledQueued) RecordHistory(q);
        foreach (var eid in activeEngineIds) _engine.CancelTransfer(eid, "cancelled_all");
        QueueChanged?.Invoke();
    }

    public int ClearFinished()
    {
        int removed;
        lock (_lock)
        {
            removed = _items.RemoveAll(i => IsTerminal(i.State));
        }
        if (removed > 0)
        {
            QueueChanged?.Invoke();
        }
        return removed;
    }

    public bool RetryItem(string idOrTransferId)
    {
        string? peerId = null;
        string? sourcePath = null;
        lock (_lock)
        {
            var item = _items.FirstOrDefault(i => i.QueueId == idOrTransferId || i.EngineTransferId == idOrTransferId);
            if (item is not null && item.Direction == FileTransferDirection.WindowsToAndroid &&
                item.State is FileTransferState.Failed or FileTransferState.Cancelled or FileTransferState.Rejected or FileTransferState.Interrupted)
            {
                peerId = item.PeerDeviceId;
                if (item.Grant is not null) return false;
                sourcePath = item.SourceFilePath;
            }
            else
            {
                var hist = _historyStore.GetEntries().FirstOrDefault(h => h.TransferId == idOrTransferId);
                if (hist is not null && hist.Direction == FileTransferDirection.WindowsToAndroid)
                {
                    peerId = hist.PeerDeviceId;
                    sourcePath = hist.SourceFilePath;
                }
            }
        }

        if (string.IsNullOrEmpty(peerId) || string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath))
        {
            return false;
        }
        var (queued, _) = EnqueueOutgoingFiles(peerId, [sourcePath]);
        return queued > 0;
    }

    public void AcceptIncomingBatch(string batchId, string? destinationDirectory = null)
    {
        List<string> ids;
        lock (_lock)
        {
            _rejectedBatchIds.Remove(batchId);
            _acceptedBatchDestinations[batchId] = destinationDirectory;
            ids = _items
                .Where(i => i.BatchId == batchId &&
                    i.Direction == FileTransferDirection.AndroidToWindows &&
                    i.State == FileTransferState.Offered &&
                    i.EngineTransferId is not null)
                .Select(i => i.EngineTransferId!)
                .ToList();
        }
        foreach (var id in ids)
        {
            _engine.AcceptIncomingOffer(id, destinationDirectory);
        }
    }

    public void RejectIncomingBatch(string batchId)
    {
        List<string> ids;
        lock (_lock)
        {
            _rejectedBatchIds.Add(batchId);
            ids = _items
                .Where(i => i.BatchId == batchId &&
                    i.Direction == FileTransferDirection.AndroidToWindows &&
                    i.State == FileTransferState.Offered &&
                    i.EngineTransferId is not null)
                .Select(i => i.EngineTransferId!)
                .ToList();
        }
        foreach (var id in ids)
        {
            _engine.RejectIncomingOffer(id, "batch_rejected_by_user");
        }
    }

    private void PumpNextForPeer(string peerDeviceId)
    {
        QueueItem? nextToStart = null;
        lock (_lock)
        {
            var hasActive = _items.Any(i =>
                i.PeerDeviceId == peerDeviceId &&
                i.State is FileTransferState.Offered or FileTransferState.Accepted or FileTransferState.Transferring or FileTransferState.Verifying);
            if (hasActive || _inFlightOffers.ContainsKey(peerDeviceId)) return;

            nextToStart = _items.LastOrDefault(i => i.PeerDeviceId == peerDeviceId &&
                i.Direction == FileTransferDirection.WindowsToAndroid && i.State == FileTransferState.Queued);
            if (nextToStart is null) return;
            _inFlightOffers[peerDeviceId] = nextToStart;
        }

        var (accepted, transferId, err) = _engine.OfferOutgoingFile(
            peerDeviceId,
            nextToStart.SourceFilePath ?? string.Empty,
            nextToStart.BatchId,
            nextToStart.QueuePosition,
            nextToStart.TotalInBatch,
            nextToStart.BatchTotalBytes,
            transferId: nextToStart.EngineTransferId ?? nextToStart.QueueId,
            relativePath: nextToStart.RelativePath,
            isDirectory: nextToStart.IsDirectory,
            resumeFromOffset: nextToStart.BytesTransferred,
            collisionPolicy: nextToStart.CollisionPolicy,
            expectedFingerprint: nextToStart.SourceFingerprint,
            clipboardAction: nextToStart.ClipboardAction,
            grant: nextToStart.Grant);

        lock (_lock)
        {
            _inFlightOffers.Remove(peerDeviceId);
            if (accepted && transferId is not null)
            {
                nextToStart.EngineTransferId = transferId;
                if (nextToStart.State == FileTransferState.Queued) nextToStart.State = FileTransferState.Offered;
            }
            else if (err is not null && err.Contains("not currently connected", StringComparison.OrdinalIgnoreCase))
            {
                nextToStart.State = FileTransferState.Disconnected;
                nextToStart.ErrorCode = "disconnected";
                nextToStart.ErrorMessage = err;
            }
            else
            {
                nextToStart.State = FileTransferState.Failed;
                nextToStart.ErrorCode = "offer_failed";
                nextToStart.ErrorMessage = err ?? "Failed to offer file.";
                _checkpointStore?.Remove(nextToStart.EngineTransferId ?? nextToStart.QueueId);
                RecordHistory(nextToStart);
                // Continue with remaining queued files after an individual failure
            }
        }

        QueueChanged?.Invoke();
        if (!accepted || IsTerminal(nextToStart.State))
        {
            PumpNextForPeer(peerDeviceId);
        }
    }

    private void OnEngineTransferUpdated(FileTransferSnapshot snap)
    {
        QueueItem? item;
        bool shouldAutoAccept = false;
        string? autoAcceptDestination = null;
        bool shouldRejectBatch = false;
        bool reachedTerminal = false;

        lock (_lock)
        {
            item = _items.FirstOrDefault(i => i.EngineTransferId == snap.TransferId);
            if (item is null &&
                _inFlightOffers.TryGetValue(snap.PeerDeviceId, out var offering) &&
                offering.FileName == snap.FileName &&
                snap.Direction == FileTransferDirection.WindowsToAndroid)
            {
                item = offering;
                item.EngineTransferId = snap.TransferId;
            }
            if (item is null)
            {
                item = new QueueItem
                {
                    QueueId = snap.TransferId,
                    EngineTransferId = snap.TransferId,
                    PeerDeviceId = snap.PeerDeviceId,
                    PeerDeviceName = _resolvePeerName(snap.PeerDeviceId),
                    Direction = snap.Direction,
                    FileName = snap.FileName,
                    TotalBytes = snap.TotalBytes,
                    BatchId = snap.BatchId,
                    QueuePosition = snap.BatchIndex ?? 1,
                    TotalInBatch = snap.BatchTotalFiles ?? 1,
                    BatchTotalBytes = snap.BatchTotalBytes ?? snap.TotalBytes,
                    State = snap.State
                };
                _items.Insert(0, item);
            }

            item.State = snap.State;
            item.IsManuallyPaused = snap.IsManuallyPaused;
            item.BytesTransferred = snap.BytesTransferred;
            item.FinalFilePath = snap.FinalFilePath;
            item.ErrorCode = snap.ErrorCode;
            item.ErrorMessage = snap.ErrorMessage;

            if (snap.SpeedBytesPerSec > 0)
            {
                item.SmoothedSpeed = item.SmoothedSpeed <= 0
                    ? snap.SpeedBytesPerSec
                    : (0.3 * snap.SpeedBytesPerSec) + (0.7 * item.SmoothedSpeed);
                var speed = (long)Math.Round(item.SmoothedSpeed);
                item.EtaSeconds = speed > 0 && item.TotalBytes > item.BytesTransferred
                    ? (item.TotalBytes - item.BytesTransferred) / speed
                    : 0;
            }
            else if (IsTerminal(snap.State))
            {
                item.EtaSeconds = 0;
            }

            var shouldRejectClipboard = false;
            if (snap.Direction == FileTransferDirection.AndroidToWindows && snap.State == FileTransferState.Offered)
            {
                if (snap.ClipboardAction == ClipboardTransferActions.ClipboardImage)
                {
                    shouldRejectClipboard = true;
                }
                else if (snap.BatchId is not null && _rejectedBatchIds.Contains(snap.BatchId))
                {
                    shouldRejectBatch = true;
                }
                else if (snap.BatchId is not null && _acceptedBatchDestinations.TryGetValue(snap.BatchId, out var batchDest))
                {
                    shouldAutoAccept = true;
                    autoAcceptDestination = batchDest;
                }
                else if (snap.WasAccepted || _autoAcceptDeviceIds.Contains(snap.PeerDeviceId))
                {
                    shouldAutoAccept = true;
                }
            }

            reachedTerminal = IsTerminal(snap.State);
            if (reachedTerminal && snap.ClipboardAction is null)
            {
                RecordHistory(item);
            }
            if (reachedTerminal && snap.ClipboardAction == ClipboardTransferActions.ClipboardImage &&
                item.Direction == FileTransferDirection.WindowsToAndroid &&
                !string.IsNullOrEmpty(item.SourceFilePath) &&
                item.SourceFilePath.Contains("NexusClipboard", StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(item.SourceFilePath); } catch { }
            }
            if (shouldRejectClipboard)
            {
                _ = Task.Run(() => _engine.RejectIncomingOffer(snap.TransferId, "clipboard_receive_disabled"));
            }
        }

        if (shouldRejectBatch)
        {
            _engine.RejectIncomingOffer(snap.TransferId, "batch_rejected_by_user");
        }
        else if (shouldAutoAccept)
        {
            _engine.AcceptIncomingOffer(snap.TransferId, autoAcceptDestination ?? _getDefaultReceiveDir());
        }

        if (reachedTerminal)
        {
            PumpNextForPeer(snap.PeerDeviceId);
        }

        QueueChanged?.Invoke();
    }

    private void RecordHistory(QueueItem item)
    {
        var id = item.EngineTransferId ?? item.QueueId;
        _historyStore.RecordOrUpdate(new TransferHistoryEntry(
            TransferId: id,
            FileName: item.FileName,
            FileSizeBytes: item.TotalBytes,
            Direction: item.Direction,
            PeerDeviceId: item.PeerDeviceId,
            PeerDeviceName: item.PeerDeviceName,
            TimestampUtc: DateTimeOffset.UtcNow,
            FinalStatus: item.State,
            SavedFilePath: item.FinalFilePath,
            SourceFilePath: item.Grant is null ? item.SourceFilePath : null,
            ErrorMessage: item.ErrorMessage));
    }

    private static bool IsTerminal(FileTransferState state) =>
        state is FileTransferState.Completed or FileTransferState.Rejected or FileTransferState.Cancelled or FileTransferState.Failed;
}
