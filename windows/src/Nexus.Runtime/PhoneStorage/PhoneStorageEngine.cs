using System.Text.Json;
using Nexus.Core.Protocol;
using Nexus.Host.Transfers;

namespace Nexus.Runtime.PhoneStorage;

public sealed record PhoneStorageDeviceSnapshot(
    string DeviceId,
    bool IsSupportedByPeer,
    bool AccessGranted,
    string? RootName,
    string? StatusMessage,
    string CurrentPath,
    string? ParentPath,
    IReadOnlyList<PhoneStorageEntryPayload> Entries,
    bool IsLoading,
    string? ErrorMessage,
    bool HasLoadedListing = false);

public sealed record ClipboardCopyReadyEvent(
    string DeviceId,
    string BatchKey,
    IReadOnlyList<string> LocalPaths,
    string SummaryMessage);

/// <summary>
/// Manages ephemeral RAM-only Phone Storage browsing state, chunked directory listing
/// reassembly, and requested download destination tracking for paired Android peers.
/// </summary>
public sealed class PhoneStorageEngine : IDisposable
{
    private const int MaxCachedDirectoriesPerPeer = 32;
    private static readonly TimeSpan DirectoryCacheLifetime = TimeSpan.FromSeconds(30);

    private sealed class PeerState
    {
        public string SessionId { get; set; } = string.Empty;
        public bool IsSupported { get; set; }
        public bool AccessGranted { get; set; }
        public string? RootName { get; set; }
        public string? StatusMessage { get; set; }
        public string CurrentPath { get; set; } = string.Empty;
        public string? ParentPath { get; set; }
        public List<PhoneStorageEntryPayload> Entries { get; set; } = [];
        public bool IsLoading { get; set; }
        public string? ErrorMessage { get; set; }
        public bool HasLoadedListing { get; set; }
        public string? ActiveRequestId { get; set; }
        public string? ActiveRequestPath { get; set; }
        public PendingListChunks? PendingChunks { get; set; }
        public Dictionary<string, CachedDirectoryListing> DirectoryCache { get; } = new(StringComparer.Ordinal);
    }

    private sealed record CachedDirectoryListing(
        string Path,
        string? ParentPath,
        IReadOnlyList<PhoneStorageEntryPayload> Entries,
        DateTimeOffset CachedAtUtc);

    private sealed class PendingListChunks
    {
        public string RequestId { get; init; } = string.Empty;
        public string Path { get; init; } = string.Empty;
        public string? ParentPath { get; set; }
        public int TotalChunks { get; set; }
        public Dictionary<int, IReadOnlyList<PhoneStorageEntryPayload>> Chunks { get; } = new();
    }

    private sealed class PendingDownloadTarget
    {
        public required string DeviceId { get; init; }
        public required string DestinationDirectory { get; init; }
        public required bool IsClipboardCopy { get; init; }
        public required DateTimeOffset CreatedAtUtc { get; init; }
        public string? AndroidBatchId { get; set; }
        public int ExpectedFiles { get; set; }
        public HashSet<string> ActiveTransferIds { get; } = new(StringComparer.Ordinal);
        public List<string> CompletedPaths { get; } = [];
        public int TerminalCount { get; set; }
    }

    private readonly Func<string, string, string, object, bool> _sendControlMessage;
    private readonly Action<string>? _log;
    private readonly object _lock = new();
    private readonly Dictionary<string, PeerState> _peers = new(StringComparer.Ordinal);
    private readonly List<PendingDownloadTarget> _pendingDownloads = [];
    private readonly Dictionary<string, PendingDownloadTarget> _transferToTarget = new(StringComparer.Ordinal);
    private bool _disposed;

    public event Action<string>? StateChanged;
    public event Action<ClipboardCopyReadyEvent>? ClipboardCopyReady;

    public PhoneStorageEngine(
        Func<string, string, string, object, bool> sendControlMessage,
        Action<string>? log = null)
    {
        _sendControlMessage = sendControlMessage;
        _log = log;
    }

    public void OnPeerConnected(string deviceId, IReadOnlyList<string> capabilities, string sessionId)
    {
        var supported = capabilities.Contains(Capabilities.PhoneStorageV1, StringComparer.Ordinal);
        lock (_lock)
        {
            if (_disposed) return;
            _peers[deviceId] = new PeerState
            {
                SessionId = sessionId,
                IsSupported = supported,
                StatusMessage = supported
                    ? "Checking phone storage access..."
                    : "Connected Android app does not advertise phone.storage.v1."
            };
        }
        StateChanged?.Invoke(deviceId);
        if (supported)
        {
            RequestAccessStatus(deviceId);
        }
    }

    public void OnPeerDisconnected(string deviceId)
    {
        lock (_lock)
        {
            _peers.Remove(deviceId);
            _pendingDownloads.RemoveAll(t => t.DeviceId == deviceId && t.ActiveTransferIds.Count == 0);
        }
        StateChanged?.Invoke(deviceId);
    }

    public void RevokePeer(string deviceId)
    {
        lock (_lock)
        {
            _peers.Remove(deviceId);
            var targets = _pendingDownloads.Where(t => t.DeviceId == deviceId).ToHashSet();
            _pendingDownloads.RemoveAll(t => t.DeviceId == deviceId);
            foreach (var transferId in _transferToTarget
                .Where(pair => targets.Contains(pair.Value))
                .Select(pair => pair.Key)
                .ToList())
            {
                _transferToTarget.Remove(transferId);
            }
        }
        StateChanged?.Invoke(deviceId);
    }

    public PhoneStorageDeviceSnapshot GetSnapshot(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return new PhoneStorageDeviceSnapshot(
                string.Empty, false, false, null, "No device selected.", string.Empty, null, [], false, null);
        }

        lock (_lock)
        {
            if (!_peers.TryGetValue(deviceId, out var state))
            {
                return new PhoneStorageDeviceSnapshot(
                    deviceId, false, false, null, "Device is offline.", string.Empty, null, [], false, null);
            }
            return new PhoneStorageDeviceSnapshot(
                deviceId,
                state.IsSupported,
                state.AccessGranted,
                state.RootName,
                state.StatusMessage,
                state.CurrentPath,
                state.ParentPath,
                state.Entries.ToList(),
                state.IsLoading,
                state.ErrorMessage,
                state.HasLoadedListing);
        }
    }

    public bool RequestAccessStatus(string deviceId)
    {
        string sessionId;
        lock (_lock)
        {
            if (_disposed || !_peers.TryGetValue(deviceId, out var state) || !state.IsSupported)
                return false;
            sessionId = state.SessionId;
        }
        return _sendControlMessage(
            deviceId,
            sessionId,
            MessageTypes.PhoneStorageAccessRequest,
            new PhoneStorageAccessRequestPayload());
    }

    public bool ListDirectory(string deviceId, string path, bool forceRefresh = false)
    {
        if (!TryNormalizePath(path, out var normalized))
        {
            lock (_lock)
            {
                if (_peers.TryGetValue(deviceId, out var state))
                {
                    state.IsLoading = false;
                    state.ErrorMessage = "The requested phone storage path is invalid or too long.";
                }
            }
            StateChanged?.Invoke(deviceId);
            return false;
        }

        string sessionId;
        string? requestId = null;
        string? requestToCancel = null;
        var servedFromCache = false;
        lock (_lock)
        {
            if (_disposed || !_peers.TryGetValue(deviceId, out var state) || !state.IsSupported)
                return false;
            if (!forceRefresh &&
                state.ActiveRequestId is not null &&
                string.Equals(state.ActiveRequestPath, normalized, StringComparison.Ordinal))
            {
                return true;
            }

            sessionId = state.SessionId;
            requestToCancel = state.ActiveRequestId;
            state.DirectoryCache.TryGetValue(normalized, out var cached);
            var hasCachedListing = cached is not null;
            var cacheIsFresh = hasCachedListing &&
                DateTimeOffset.UtcNow - cached!.CachedAtUtc <= DirectoryCacheLifetime;

            state.CurrentPath = normalized;
            state.ParentPath = hasCachedListing
                ? cached!.ParentPath
                : string.IsNullOrEmpty(normalized)
                    ? null
                    : normalized.Contains('/')
                        ? normalized[..normalized.LastIndexOf('/')]
                        : string.Empty;
            state.Entries = hasCachedListing ? cached!.Entries.ToList() : [];
            state.ErrorMessage = null;
            state.PendingChunks = null;

            if (cacheIsFresh && !forceRefresh)
            {
                state.IsLoading = false;
                state.HasLoadedListing = true;
                state.ActiveRequestId = null;
                state.ActiveRequestPath = null;
                servedFromCache = true;
            }
            else
            {
                requestId = Guid.NewGuid().ToString("N")[..12];
                state.IsLoading = true;
                state.HasLoadedListing = false;
                state.ActiveRequestId = requestId;
                state.ActiveRequestPath = normalized;
            }
        }

        CancelListingRequest(deviceId, sessionId, requestToCancel);
        StateChanged?.Invoke(deviceId);
        if (servedFromCache) return true;

        var sent = _sendControlMessage(
            deviceId,
            sessionId,
            MessageTypes.PhoneStorageListRequest,
            new PhoneStorageListRequestPayload(normalized, requestId!));
        if (!sent)
        {
            lock (_lock)
            {
                if (_peers.TryGetValue(deviceId, out var state))
                {
                    state.IsLoading = false;
                    state.ErrorMessage = "Failed to send directory listing request.";
                    state.ActiveRequestId = null;
                    state.ActiveRequestPath = null;
                }
            }
            StateChanged?.Invoke(deviceId);
        }
        return sent;
    }

    public (bool Sent, string? ErrorMessage) RequestDownload(
        string deviceId,
        IReadOnlyList<string> paths,
        string destinationDirectory,
        bool isClipboardCopy = false)
    {
        if (string.IsNullOrWhiteSpace(destinationDirectory) ||
            paths.Count == 0 || paths.Count > PhoneStorageProtocolBounds.MaxDownloadPathsPerRequest)
        {
            return (false, $"Choose a download folder and select between 1 and {PhoneStorageProtocolBounds.MaxDownloadPathsPerRequest} items.");
        }

        string sessionId;
        var batchKey = Guid.NewGuid().ToString("N")[..12];
        var cleanedPaths = new List<string>(paths.Count);
        foreach (var path in paths)
        {
            if (!TryNormalizePath(path, out var normalized) || string.IsNullOrEmpty(normalized))
            {
                return (false, "The selected phone storage path is invalid or too long.");
            }
            if (!cleanedPaths.Contains(normalized, StringComparer.Ordinal))
            {
                cleanedPaths.Add(normalized);
            }
        }
        if (cleanedPaths.Count == 0)
        {
            return (false, "No valid file or folder paths selected.");
        }

        lock (_lock)
        {
            if (_disposed || !_peers.TryGetValue(deviceId, out var state) || !state.IsSupported)
                return (false, "Device is not connected or does not support Phone Storage.");
            if (!state.AccessGranted)
                return (false, "Grant folder access on your Android phone first.");
            sessionId = state.SessionId;

            PruneExpiredDownloadsLocked();
            _pendingDownloads.Add(new PendingDownloadTarget
            {
                DeviceId = deviceId,
                DestinationDirectory = destinationDirectory,
                IsClipboardCopy = isClipboardCopy,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                AndroidBatchId = batchKey
            });
        }

        var sent = _sendControlMessage(
            deviceId,
            sessionId,
            MessageTypes.PhoneStorageDownloadRequest,
            new PhoneStorageDownloadRequestPayload(cleanedPaths[0], cleanedPaths, batchKey));

        if (!sent)
        {
            lock (_lock)
            {
                _pendingDownloads.RemoveAll(t => t.DeviceId == deviceId && t.AndroidBatchId == batchKey);
            }
            return (false, "Could not send download request to Android.");
        }

        return (true, null);
    }

    public bool TryBindIncomingTransferDestination(
        FileTransferSnapshot snapshot,
        out string? destinationDirectory)
    {
        destinationDirectory = null;
        if (snapshot.Direction != FileTransferDirection.AndroidToWindows) return false;

        lock (_lock)
        {
            PruneExpiredDownloadsLocked();
            var target = _pendingDownloads.FirstOrDefault(t =>
                t.DeviceId == snapshot.PeerDeviceId &&
                !string.IsNullOrWhiteSpace(snapshot.BatchId) &&
                t.AndroidBatchId == snapshot.BatchId);
            if (target is null) return false;

            if (snapshot.BatchTotalFiles is > 0)
            {
                target.ExpectedFiles = snapshot.BatchTotalFiles.Value;
            }
            else if (target.ExpectedFiles == 0)
            {
                target.ExpectedFiles = 1;
            }

            target.ActiveTransferIds.Add(snapshot.TransferId);
            _transferToTarget[snapshot.TransferId] = target;
            destinationDirectory = target.DestinationDirectory;
            return true;
        }
    }

    public void OnTransferUpdated(FileTransferSnapshot snapshot)
    {
        if (snapshot.Direction != FileTransferDirection.AndroidToWindows) return;
        if (snapshot.State is not (FileTransferState.Completed or FileTransferState.Failed or FileTransferState.Cancelled or FileTransferState.Rejected))
            return;

        ClipboardCopyReadyEvent? copyEvent = null;
        lock (_lock)
        {
            if (!_transferToTarget.TryGetValue(snapshot.TransferId, out var target))
                return;
            _transferToTarget.Remove(snapshot.TransferId);
            target.TerminalCount++;
            if (snapshot.State == FileTransferState.Completed && !string.IsNullOrWhiteSpace(snapshot.FinalFilePath))
            {
                target.CompletedPaths.Add(snapshot.FinalFilePath);
            }

            var expected = Math.Max(target.ExpectedFiles, target.ActiveTransferIds.Count);
            if (target.TerminalCount >= expected)
            {
                _pendingDownloads.Remove(target);
                if (target.IsClipboardCopy && target.CompletedPaths.Count > 0)
                {
                    var topLevel = ResolveTopLevelPaths(target.DestinationDirectory, target.CompletedPaths);
                    if (topLevel.Count > 0)
                    {
                        copyEvent = new ClipboardCopyReadyEvent(
                            target.DeviceId,
                            target.AndroidBatchId ?? Guid.NewGuid().ToString("N"),
                            topLevel,
                            $"Copied {topLevel.Count} item(s) to Windows clipboard. Press Ctrl+V in any folder to paste.");
                    }
                }
            }
        }

        if (copyEvent is not null)
        {
            ClipboardCopyReady?.Invoke(copyEvent);
        }
    }

    public void HandleIncomingControlMessage(string deviceId, string sessionId, string msgType, JsonElement? payload)
    {
        if (_disposed || payload is null) return;

        switch (msgType)
        {
            case MessageTypes.PhoneStorageAccessStatus:
            {
                PhoneStorageAccessStatusPayload? status;
                try { status = payload.Value.Deserialize<PhoneStorageAccessStatusPayload>(ProtocolJson.Options); }
                catch (JsonException ex)
                {
                    SetPeerProtocolError(deviceId, sessionId, $"Invalid phone storage access response: {ex.Message}");
                    return;
                }
                if (status is null) return;

                var shouldListRoot = false;
                lock (_lock)
                {
                    if (!_peers.TryGetValue(deviceId, out var peer) || peer.SessionId != sessionId) return;
                    var becameGranted = !peer.AccessGranted && status.Granted;
                    peer.AccessGranted = status.Granted;
                    peer.RootName = status.RootName;
                    peer.StatusMessage = status.Message;
                    if (!status.Granted)
                    {
                        peer.Entries = [];
                        peer.CurrentPath = string.Empty;
                        peer.ParentPath = null;
                    }
                    else if (becameGranted && peer.Entries.Count == 0)
                    {
                        shouldListRoot = true;
                    }
                }
                StateChanged?.Invoke(deviceId);
                if (shouldListRoot)
                {
                    ListDirectory(deviceId, string.Empty);
                }
                break;
            }

            case MessageTypes.PhoneStorageListResponse:
            {
                PhoneStorageListResponsePayload? resp;
                try { resp = payload.Value.Deserialize<PhoneStorageListResponsePayload>(ProtocolJson.Options); }
                catch (JsonException ex)
                {
                    _log?.Invoke($"[PhoneStorage] Invalid directory response from {deviceId}: {ex.Message}");
                    SetPeerProtocolError(deviceId, sessionId, "The phone returned an invalid directory response.", clearListing: true);
                    return;
                }
                if (resp is null) return;

                lock (_lock)
                {
                    if (!_peers.TryGetValue(deviceId, out var peer) || peer.SessionId != sessionId) return;
                    if (!string.Equals(peer.ActiveRequestId, resp.RequestId, StringComparison.Ordinal) ||
                        !string.Equals(peer.ActiveRequestPath, resp.Path, StringComparison.Ordinal))
                    {
                        return;
                    }

                    if (!resp.Success)
                    {
                        peer.IsLoading = false;
                        peer.HasLoadedListing = true;
                        peer.ErrorMessage = resp.Error ?? "Failed to list phone directory.";
                        peer.PendingChunks = null;
                        peer.ActiveRequestId = null;
                        peer.ActiveRequestPath = null;
                    }
                    else if (!IsValidDirectoryChunk(resp))
                    {
                        peer.IsLoading = false;
                        peer.HasLoadedListing = true;
                        peer.ErrorMessage = "The phone returned an invalid directory listing.";
                        peer.PendingChunks = null;
                        peer.ActiveRequestId = null;
                        peer.ActiveRequestPath = null;
                    }
                    else
                    {
                        var totalChunks = resp.TotalChunks;
                        if (totalChunks == 1)
                        {
                            peer.CurrentPath = resp.Path;
                            peer.ParentPath = resp.ParentPath;
                            peer.Entries = resp.Entries.ToList();
                            peer.IsLoading = false;
                            peer.HasLoadedListing = true;
                            peer.ErrorMessage = null;
                            peer.PendingChunks = null;
                            peer.ActiveRequestId = null;
                            peer.ActiveRequestPath = null;
                            CacheDirectoryListing(peer, resp.Path, resp.ParentPath, peer.Entries);
                        }
                        else if (peer.PendingChunks is null)
                        {
                            peer.PendingChunks = new PendingListChunks
                            {
                                RequestId = resp.RequestId!,
                                Path = resp.Path,
                                ParentPath = resp.ParentPath,
                                TotalChunks = totalChunks
                            };
                            AddDirectoryChunk(peer, resp);
                        }
                        else if (peer.PendingChunks.RequestId != resp.RequestId ||
                            peer.PendingChunks.Path != resp.Path ||
                            peer.PendingChunks.ParentPath != resp.ParentPath ||
                            peer.PendingChunks.TotalChunks != totalChunks)
                        {
                            peer.IsLoading = false;
                            peer.ErrorMessage = "The phone returned inconsistent directory chunks.";
                            peer.PendingChunks = null;
                        }
                        else
                        {
                            AddDirectoryChunk(peer, resp);
                        }
                    }
                }
                StateChanged?.Invoke(deviceId);
                break;
            }

            case MessageTypes.PhoneStorageDownloadResponse:
            {
                PhoneStorageDownloadResponsePayload? resp;
                try { resp = payload.Value.Deserialize<PhoneStorageDownloadResponsePayload>(ProtocolJson.Options); }
                catch (JsonException ex)
                {
                    _log?.Invoke($"[PhoneStorage] Invalid download response from {deviceId}: {ex.Message}");
                    SetPeerProtocolError(deviceId, sessionId, "The phone returned an invalid download response.");
                    return;
                }
                if (resp is null) return;

                lock (_lock)
                {
                    if (!_peers.TryGetValue(deviceId, out var peer) || peer.SessionId != sessionId) return;
                    if (!string.IsNullOrWhiteSpace(resp.BatchId))
                    {
                        var target = _pendingDownloads.FirstOrDefault(t =>
                            t.DeviceId == deviceId && t.AndroidBatchId == resp.BatchId);
                        if (target is not null)
                        {
                            if (!resp.Accepted)
                            {
                                _pendingDownloads.Remove(target);
                            }
                            else
                            {
                                target.ExpectedFiles = resp.QueuedCount;
                            }
                        }
                    }

                    peer.StatusMessage = resp.Message;
                    peer.ErrorMessage = resp.Accepted ? null : resp.Message ?? "Phone could not start the download.";
                }
                StateChanged?.Invoke(deviceId);
                if (!resp.Accepted) _log?.Invoke($"[PhoneStorage] Download rejected: {resp.Message}");
                break;
            }
        }
    }

    private void SetPeerProtocolError(string deviceId, string sessionId, string message, bool clearListing = false)
    {
        lock (_lock)
        {
            if (!_peers.TryGetValue(deviceId, out var peer) || peer.SessionId != sessionId) return;
            peer.ErrorMessage = message;
            if (clearListing)
            {
                peer.IsLoading = false;
                peer.HasLoadedListing = true;
                peer.PendingChunks = null;
                peer.ActiveRequestId = null;
                peer.ActiveRequestPath = null;
            }
        }
        StateChanged?.Invoke(deviceId);
    }

    private static bool IsValidDirectoryChunk(PhoneStorageListResponsePayload response)
    {
        if (response.Path is null ||
            response.Entries is null ||
            response.TotalChunks is < 1 or > PhoneStorageProtocolBounds.MaxDirectoryChunks ||
            response.ChunkIndex < 0 ||
            response.ChunkIndex >= response.TotalChunks ||
            response.Entries.Count > PhoneStorageProtocolBounds.MaxEntriesPerChunk ||
            response.Path.Length > PhoneStorageProtocolBounds.MaxPathLength)
        {
            return false;
        }

        var expectedParent = string.IsNullOrEmpty(response.Path)
            ? null
            : response.Path.Contains('/')
                ? response.Path[..response.Path.LastIndexOf('/')]
                : string.Empty;
        if (!string.Equals(response.ParentPath, expectedParent, StringComparison.Ordinal) ||
            !TryNormalizePath(response.Path, out var normalizedPath) ||
            normalizedPath != response.Path)
        {
            return false;
        }

        foreach (var entry in response.Entries)
        {
            if (entry is null ||
                string.IsNullOrWhiteSpace(entry.Name) ||
                entry.Path is null ||
                entry.Name is "." or ".." ||
                entry.Name.Contains('/') ||
                entry.Name.Contains('\\') ||
                entry.Name.Any(char.IsControl) ||
                entry.SizeBytes < 0 ||
                entry.Path.Length > PhoneStorageProtocolBounds.MaxPathLength ||
                !TryNormalizePath(entry.Path, out var normalizedEntryPath) ||
                normalizedEntryPath != entry.Path)
            {
                return false;
            }

            var expectedPath = string.IsNullOrEmpty(response.Path)
                ? entry.Name
                : $"{response.Path}/{entry.Name}";
            if (!string.Equals(entry.Path, expectedPath, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static void AddDirectoryChunk(PeerState peer, PhoneStorageListResponsePayload response)
    {
        var pending = peer.PendingChunks!;
        pending.Chunks[response.ChunkIndex] = response.Entries;
        if (pending.Chunks.Count < pending.TotalChunks) return;

        var merged = new List<PhoneStorageEntryPayload>();
        for (var index = 0; index < pending.TotalChunks; index++)
        {
            if (!pending.Chunks.TryGetValue(index, out var chunk)) return;
            merged.AddRange(chunk);
        }
        peer.CurrentPath = pending.Path;
        peer.ParentPath = pending.ParentPath;
        peer.Entries = merged;
        peer.IsLoading = false;
        peer.HasLoadedListing = true;
        peer.ErrorMessage = null;
        peer.PendingChunks = null;
        peer.ActiveRequestId = null;
        peer.ActiveRequestPath = null;
        CacheDirectoryListing(peer, pending.Path, pending.ParentPath, merged);
    }

    private static void CacheDirectoryListing(
        PeerState peer,
        string path,
        string? parentPath,
        IReadOnlyList<PhoneStorageEntryPayload> entries)
    {
        peer.DirectoryCache[path] = new CachedDirectoryListing(
            path,
            parentPath,
            entries.ToList(),
            DateTimeOffset.UtcNow);
        while (peer.DirectoryCache.Count > MaxCachedDirectoriesPerPeer)
        {
            var oldestPath = peer.DirectoryCache
                .MinBy(pair => pair.Value.CachedAtUtc)
                .Key;
            peer.DirectoryCache.Remove(oldestPath);
        }
    }

    private void CancelListingRequest(string deviceId, string sessionId, string? requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId)) return;
        var sent = _sendControlMessage(
            deviceId,
            sessionId,
            MessageTypes.PhoneStorageListCancel,
            new PhoneStorageListCancelPayload(requestId));
        if (!sent)
        {
            _log?.Invoke($"[PhoneStorage] Could not cancel superseded listing request for {deviceId}.");
        }
    }

    private static List<string> ResolveTopLevelPaths(string rootDir, List<string> completedFiles)
    {
        var fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in completedFiles)
        {
            var full = Path.GetFullPath(path);
            if (!full.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(full);
                continue;
            }
            var rel = full[fullRoot.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var firstSeg = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(firstSeg))
            {
                result.Add(Path.Combine(fullRoot, firstSeg));
            }
        }
        return result.ToList();
    }

    private void PruneExpiredDownloadsLocked()
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-10);
        _pendingDownloads.RemoveAll(t => t.CreatedAtUtc < cutoff && t.ActiveTransferIds.Count == 0);
    }

    private static bool TryNormalizePath(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrEmpty(raw)) return true;
        var trimmed = raw.Trim('/');
        if (trimmed.Length > PhoneStorageProtocolBounds.MaxPathLength ||
            trimmed.Contains('\\') ||
            trimmed.Any(char.IsControl))
        {
            return false;
        }
        if (trimmed.Length == 0) return true;
        var segments = trimmed.Split('/');
        if (segments.Any(segment => segment.Length == 0 || segment is "." or ".."))
        {
            return false;
        }
        normalized = string.Join('/', segments);
        return true;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _peers.Clear();
            _pendingDownloads.Clear();
            _transferToTarget.Clear();
        }
    }
}
