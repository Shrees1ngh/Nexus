using System.Text.Json;
using Nexus.Core.Protocol;

namespace Nexus.Host.Transfers;

public sealed record TransferHistoryEntry(
    string TransferId,
    string FileName,
    long FileSizeBytes,
    FileTransferDirection Direction,
    string PeerDeviceId,
    string PeerDeviceName,
    DateTimeOffset TimestampUtc,
    FileTransferState FinalStatus,
    string? SavedFilePath = null,
    string? SourceFilePath = null,
    string? ErrorMessage = null);

/// <summary>
/// Lightweight, atomic persistent JSON store for local transfer history.
/// Never stores authorization tokens or file contents. Clearing history never deletes received files.
/// Incomplete entries from a previous process are marked Interrupted and never auto-restarted.
/// </summary>
public sealed class TransferHistoryStore
{
    public const int MaxEntries = 200;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _historyPath;
    private readonly object _lock = new();
    private List<TransferHistoryEntry> _entries = [];

    public TransferHistoryStore(string? dataDir = null)
    {
        var baseDir = dataDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Nexus");
        _historyPath = Path.Combine(baseDir, "transfer-history.json");
        LoadInternal();
    }

    public string HistoryPath => _historyPath;

    public IReadOnlyList<TransferHistoryEntry> GetEntries()
    {
        lock (_lock)
        {
            return _entries.ToList();
        }
    }

    public void RecordOrUpdate(TransferHistoryEntry entry)
    {
        lock (_lock)
        {
            var idx = _entries.FindIndex(e => string.Equals(e.TransferId, entry.TransferId, StringComparison.Ordinal));
            if (idx >= 0)
            {
                _entries[idx] = entry;
            }
            else
            {
                _entries.Insert(0, entry);
                if (_entries.Count > MaxEntries)
                {
                    _entries.RemoveRange(MaxEntries, _entries.Count - MaxEntries);
                }
            }
            SaveLocked();
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
            SaveLocked();
        }
    }

    private void LoadInternal()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(_historyPath))
                {
                    _entries = [];
                    return;
                }
                var json = File.ReadAllText(_historyPath);
                var loaded = JsonSerializer.Deserialize<List<TransferHistoryEntry>>(json, JsonOptions) ?? [];
                var migrated = false;
                for (var i = 0; i < loaded.Count; i++)
                {
                    var item = loaded[i];
                    if (item.FinalStatus is FileTransferState.Queued or FileTransferState.Offered or
                        FileTransferState.Accepted or FileTransferState.Transferring or FileTransferState.Verifying)
                    {
                        loaded[i] = item with
                        {
                            FinalStatus = FileTransferState.Interrupted,
                            ErrorMessage = item.ErrorMessage ?? "Interrupted by application restart."
                        };
                        migrated = true;
                    }
                }
                _entries = loaded.Take(MaxEntries).ToList();
                if (migrated)
                {
                    SaveLocked();
                }
            }
            catch
            {
                _entries = [];
            }
        }
    }

    private void SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_historyPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var tmp = _historyPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_entries, JsonOptions));
            File.Move(tmp, _historyPath, overwrite: true);
        }
        catch
        {
            // History persistence must never crash active transfers
        }
    }
}
