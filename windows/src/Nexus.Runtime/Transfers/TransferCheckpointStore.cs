using System.Text.Json;
using Nexus.Core.Protocol;

namespace Nexus.Host.Transfers;

public sealed record TransferCheckpoint(
    string TransferId,
    string PeerDeviceId,
    string PeerDeviceName,
    FileTransferDirection Direction,
    string FileName,
    long TotalBytes,
    long ConfirmedOffsetBytes,
    FileTransferState State,
    bool IsManuallyPaused = false,
    string? RelativePath = null,
    bool IsDirectory = false,
    string? SourcePath = null,
    string? SourceFingerprint = null,
    string? DestinationDirectory = null,
    string? TempFilePath = null,
    string? PartialSha256Hex = null,
    FileCollisionPolicy CollisionPolicy = FileCollisionPolicy.Rename,
    string? BatchId = null,
    int? BatchIndex = null,
    int? BatchTotalFiles = null,
    long? BatchTotalBytes = null,
    int RetryCount = 0,
    DateTimeOffset UpdatedAtUtc = default,
    bool LocalSend = false);

/// <summary>
/// Atomic persistent JSON store for active, paused, and recoverable transfer checkpoints.
/// Never stores transfer authorization tokens. On startup, any in-flight state from a prior
/// process is normalized to Disconnected (or Paused if manually paused) for safe recovery.
/// </summary>
public sealed class TransferCheckpointStore
{
    public const int MaxCheckpoints = 256;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _checkpointPath;
    private readonly object _lock = new();
    private List<TransferCheckpoint> _checkpoints = [];

    public TransferCheckpointStore(string? dataDir = null)
    {
        var baseDir = dataDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Nexus");
        _checkpointPath = Path.Combine(baseDir, "transfer-checkpoints.json");
        LoadInternal();
    }

    public string CheckpointPath => _checkpointPath;

    public IReadOnlyList<TransferCheckpoint> GetAll()
    {
        lock (_lock)
        {
            return _checkpoints.ToList();
        }
    }

    public TransferCheckpoint? Get(string transferId)
    {
        lock (_lock)
        {
            return _checkpoints.FirstOrDefault(c => string.Equals(c.TransferId, transferId, StringComparison.Ordinal));
        }
    }

    public void Upsert(TransferCheckpoint checkpoint)
    {
        lock (_lock)
        {
            var stamped = checkpoint.UpdatedAtUtc == default
                ? checkpoint with { UpdatedAtUtc = DateTimeOffset.UtcNow }
                : checkpoint;
            var idx = _checkpoints.FindIndex(c => string.Equals(c.TransferId, stamped.TransferId, StringComparison.Ordinal));
            if (idx >= 0)
            {
                _checkpoints[idx] = stamped;
            }
            else
            {
                _checkpoints.Add(stamped);
                if (_checkpoints.Count > MaxCheckpoints)
                {
                    _checkpoints.RemoveAt(0);
                }
            }
            SaveLocked();
        }
    }

    public void Remove(string transferId)
    {
        lock (_lock)
        {
            var removed = _checkpoints.RemoveAll(c => string.Equals(c.TransferId, transferId, StringComparison.Ordinal));
            if (removed > 0)
            {
                SaveLocked();
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _checkpoints.Clear();
            SaveLocked();
        }
    }

    private void LoadInternal()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(_checkpointPath))
                {
                    _checkpoints = [];
                    return;
                }
                var json = File.ReadAllText(_checkpointPath);
                var loaded = JsonSerializer.Deserialize<List<TransferCheckpoint>>(json, JsonOptions) ?? [];
                var migrated = false;
                var normalized = new List<TransferCheckpoint>(loaded.Count);
                foreach (var item in loaded)
                {
                    if (item.State is FileTransferState.Completed or FileTransferState.Cancelled or FileTransferState.Rejected or FileTransferState.Failed)
                    {
                        migrated = true;
                        continue;
                    }
                    if (item.State is FileTransferState.Offered or FileTransferState.Accepted or
                        FileTransferState.Transferring or FileTransferState.Verifying or FileTransferState.Recovering)
                    {
                        normalized.Add(item with
                        {
                            State = item.IsManuallyPaused ? FileTransferState.Paused : FileTransferState.Disconnected
                        });
                        migrated = true;
                    }
                    else
                    {
                        normalized.Add(item);
                    }
                }
                _checkpoints = normalized.TakeLast(MaxCheckpoints).ToList();
                if (migrated)
                {
                    SaveLocked();
                }
            }
            catch
            {
                _checkpoints = [];
            }
        }
    }

    private void SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_checkpointPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var tmp = _checkpointPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_checkpoints, JsonOptions));
            File.Move(tmp, _checkpointPath, overwrite: true);
        }
        catch
        {
            // Checkpoint persistence must never crash active transfers.
        }
    }
}
