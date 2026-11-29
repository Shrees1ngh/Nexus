using Nexus.Core.Protocol;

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
    string? ErrorMessage);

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
        public string? SourceFilePath { get; init; }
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
            ErrorMessage);
    }

    private readonly FileTransferEngine _engine;
    private readonly TransferHistoryStore _historyStore;
    private readonly Func<string, string> _resolvePeerName;
    private readonly Func<string> _getDefaultReceiveDir;
    private readonly object _lock = new();
    private readonly List<QueueItem> _items = [];
    private readonly HashSet<string> _autoAcceptDeviceIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _rejectedBatchIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _acceptedBatchDestinations = new(StringComparer.Ordinal);
    private QueueItem? _inFlightOfferItem;

    public event Action? QueueChanged;

    public TransferQueueManager(
        FileTransferEngine engine,
        TransferHistoryStore historyStore,
        Func<string, string>? resolvePeerName = null,
        Func<string>? getDefaultReceiveDir = null)
    {
        _engine = engine;
        _historyStore = historyStore;
        _resolvePeerName = resolvePeerName ?? (id => id);
        _getDefaultReceiveDir = getDefaultReceiveDir ?? (() => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "Nexus"));

        _engine.TransferUpdated += OnEngineTransferUpdated;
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

    public (int QueuedCount, List<string> Errors) EnqueueOutgoingFiles(
        string peerDeviceId,
        IReadOnlyList<string> filePaths)
    {
        var errors = new List<string>();
        var validFiles = new List<(string Path, string Name, long Size)>();

        foreach (var path in filePaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                errors.Add($"Missing file: {path}");
                continue;
            }
            try
            {
                var fi = new FileInfo(path);
                validFiles.Add((fi.FullName, FileNameSanitizer.Sanitize(fi.Name), fi.Length));
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(path)}: {ex.Message}");
            }
        }

        if (validFiles.Count == 0) return (0, errors);

        var batchId = Guid.NewGuid().ToString("N")[..12];
        var batchTotalBytes = validFiles.Sum(f => f.Size);
        var peerName = _resolvePeerName(peerDeviceId);

        lock (_lock)
        {
            for (var i = 0; i < validFiles.Count; i++)
            {
                var (fullPath, name, size) = validFiles[i];
                var qId = Guid.NewGuid().ToString("N");
                var item = new QueueItem
                {
                    QueueId = qId,
                    PeerDeviceId = peerDeviceId,
                    PeerDeviceName = peerName,
                    Direction = FileTransferDirection.WindowsToAndroid,
                    FileName = name,
                    TotalBytes = size,
                    State = FileTransferState.Queued,
                    BatchId = batchId,
                    QueuePosition = i + 1,
                    TotalInBatch = validFiles.Count,
                    BatchTotalBytes = batchTotalBytes,
                    SourceFilePath = fullPath
                };
                _items.Insert(0, item);
            }
        }

        PumpNextForPeer(peerDeviceId);
        QueueChanged?.Invoke();
        return (validFiles.Count, errors);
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

    public void CancelItem(string idOrTransferId)
    {
        string? engineId = null;
        string? peerId = null;
        QueueItem? queuedOnly = null;

        lock (_lock)
        {
            var item = _items.FirstOrDefault(i => i.QueueId == idOrTransferId || i.EngineTransferId == idOrTransferId);
            if (item is null || IsTerminal(item.State)) return;

            if (item.State == FileTransferState.Queued || item.EngineTransferId is null)
            {
                item.State = FileTransferState.Cancelled;
                item.ErrorCode = "cancelled";
                item.ErrorMessage = "Cancelled while queued.";
                queuedOnly = item;
                peerId = item.PeerDeviceId;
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
            cancelledQueued = _items.Where(i => i.State == FileTransferState.Queued).ToList();
            foreach (var q in cancelledQueued)
            {
                q.State = FileTransferState.Cancelled;
                q.ErrorCode = "cancelled";
                q.ErrorMessage = "Cancelled all transfers.";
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
                i.Direction == FileTransferDirection.WindowsToAndroid &&
                i.State is FileTransferState.Offered or FileTransferState.Accepted or FileTransferState.Transferring or FileTransferState.Verifying);
            if (hasActive) return;

            nextToStart = _items
                .Where(i => i.PeerDeviceId == peerDeviceId &&
                    i.Direction == FileTransferDirection.WindowsToAndroid &&
                    i.State == FileTransferState.Queued)
                .OrderBy(i => i.QueuePosition)
                .FirstOrDefault();
            if (nextToStart is null) return;
            _inFlightOfferItem = nextToStart;
        }

        var (accepted, transferId, err) = _engine.OfferOutgoingFile(
            peerDeviceId,
            nextToStart.SourceFilePath!,
            nextToStart.BatchId,
            nextToStart.QueuePosition,
            nextToStart.TotalInBatch,
            nextToStart.BatchTotalBytes);

        lock (_lock)
        {
            _inFlightOfferItem = null;
            if (accepted && transferId is not null)
            {
                nextToStart.EngineTransferId = transferId;
                nextToStart.State = FileTransferState.Offered;
            }
            else
            {
                nextToStart.State = FileTransferState.Failed;
                nextToStart.ErrorCode = "offer_failed";
                nextToStart.ErrorMessage = err ?? "Failed to offer file.";
                RecordHistory(nextToStart);
                // Continue with remaining queued files after an individual failure
            }
        }

        QueueChanged?.Invoke();
        if (!accepted)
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
                _inFlightOfferItem is not null &&
                _inFlightOfferItem.PeerDeviceId == snap.PeerDeviceId &&
                _inFlightOfferItem.FileName == snap.FileName &&
                snap.Direction == FileTransferDirection.WindowsToAndroid)
            {
                item = _inFlightOfferItem;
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

            if (snap.Direction == FileTransferDirection.AndroidToWindows && snap.State == FileTransferState.Offered)
            {
                if (snap.BatchId is not null && _rejectedBatchIds.Contains(snap.BatchId))
                {
                    shouldRejectBatch = true;
                }
                else if (snap.BatchId is not null && _acceptedBatchDestinations.TryGetValue(snap.BatchId, out var batchDest))
                {
                    shouldAutoAccept = true;
                    autoAcceptDestination = batchDest;
                }
                else if (_autoAcceptDeviceIds.Contains(snap.PeerDeviceId))
                {
                    shouldAutoAccept = true;
                }
            }

            reachedTerminal = IsTerminal(snap.State);
            if (reachedTerminal)
            {
                RecordHistory(item);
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
            SourceFilePath: item.SourceFilePath,
            ErrorMessage: item.ErrorMessage));
    }

    private static bool IsTerminal(FileTransferState state) =>
        state is FileTransferState.Completed or FileTransferState.Rejected or FileTransferState.Cancelled or FileTransferState.Failed or FileTransferState.Interrupted;
}
