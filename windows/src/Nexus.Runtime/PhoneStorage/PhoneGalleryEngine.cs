using System.Text.Json;
using Nexus.Core.Protocol;
using Nexus.Host.Transfers;

namespace Nexus.Runtime.PhoneStorage;

public sealed record PhoneGalleryMediaSnapshot(
    PhoneGalleryMediaPayload Media,
    byte[]? ThumbnailBytes = null);

public sealed record PhoneGalleryDeviceSnapshot(
    string DeviceId,
    bool IsSupported,
    bool AccessGranted,
    string AccessScope,
    string? StatusMessage,
    string Collection,
    string? AlbumId,
    string SearchQuery,
    string SortOrder,
    IReadOnlyList<PhoneGalleryAlbumPayload> Albums,
    IReadOnlyList<PhoneGalleryMediaSnapshot> Items,
    bool IsLoading,
    bool HasMore,
    string? ErrorMessage);

public sealed record PhoneGalleryPreviewReadyEvent(
    string DeviceId,
    string LocalPath,
    string MediaType,
    string ItemId);

public sealed record PhoneGalleryShareReadyEvent(
    string DeviceId,
    IReadOnlyList<string> LocalPaths);

public sealed class PhoneGalleryEngine : IDisposable
{
    private sealed class PeerState
    {
        public string SessionId { get; set; } = string.Empty;
        public bool IsSupported { get; set; }
        public bool AccessGranted { get; set; }
        public string AccessScope { get; set; } = "none";
        public string? StatusMessage { get; set; }
        public string Collection { get; set; } = "all";
        public string? AlbumId { get; set; }
        public string SearchQuery { get; set; } = string.Empty;
        public string SortOrder { get; set; } = "date_desc";
        public List<PhoneGalleryAlbumPayload> Albums { get; set; } = [];
        public List<PhoneGalleryMediaSnapshot> Items { get; set; } = [];
        public bool IsLoading { get; set; }
        public bool HasMore { get; set; }
        public string? ErrorMessage { get; set; }
        public string? ActiveListRequestId { get; set; }
        public int ActiveListOffset { get; set; }
        public bool ActiveListAppends { get; set; }
        public string? ActiveAlbumsRequestId { get; set; }
        public Dictionary<string, string> PendingThumbnailRequests { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, byte[]> ThumbnailCache { get; } = new(StringComparer.Ordinal);
        public Queue<string> ThumbnailCacheOrder { get; } = new();
    }

    private sealed class PendingTransfer
    {
        public required string DeviceId { get; init; }
        public required string SessionId { get; init; }
        public required string BatchId { get; init; }
        public required string Purpose { get; init; }
        public required string DestinationDirectory { get; init; }
        public required string MediaType { get; init; }
        public required string ItemId { get; init; }
        public required DateTimeOffset CreatedAtUtc { get; init; }
        public int ExpectedFiles { get; set; }
        public int TerminalCount { get; set; }
        public int FailedCount { get; set; }
        public HashSet<string> ActiveTransferIds { get; } = new(StringComparer.Ordinal);
        public List<string> CompletedPaths { get; } = [];
    }

    private readonly Func<string, string, string, object, bool> _sendControlMessage;
    private readonly Action<string>? _log;
    private readonly object _lock = new();
    private readonly Dictionary<string, PeerState> _peers = new(StringComparer.Ordinal);
    private readonly List<PendingTransfer> _pendingTransfers = [];
    private readonly Dictionary<string, PendingTransfer> _transferTargets = new(StringComparer.Ordinal);
    private readonly HashSet<string> _previewDirectories = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    private static readonly string PreviewRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nexus",
        "PhoneGalleryPreview");
    private static readonly string ShareRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nexus",
        "PhoneGalleryShare");
    private const int MaxCachedThumbnailsPerPeer = 96;
    private const string ItemUnavailableErrorCode = "item_unavailable";

    public event Action<string>? StateChanged;
    public event Action<PhoneGalleryPreviewReadyEvent>? PreviewReady;
    public event Action<PhoneGalleryShareReadyEvent>? ShareReady;

    public PhoneGalleryEngine(
        Func<string, string, string, object, bool> sendControlMessage,
        Action<string>? log = null)
    {
        _sendControlMessage = sendControlMessage;
        _log = log;
    }

    public void OnPeerConnected(string deviceId, IReadOnlyList<string> capabilities, string sessionId)
    {
        var supported = capabilities.Contains(Capabilities.PhoneGalleryV1, StringComparer.Ordinal);
        lock (_lock)
        {
            if (_disposed) return;
            _peers[deviceId] = new PeerState
            {
                SessionId = sessionId,
                IsSupported = supported,
                StatusMessage = supported
                    ? "Checking photo and video access on Android..."
                    : "Connected Android app does not advertise phone.gallery.v1."
            };
        }
        StateChanged?.Invoke(deviceId);
        if (supported) RequestAccessStatus(deviceId);
    }

    public void OnPeerDisconnected(string deviceId)
    {
        lock (_lock)
        {
            _peers.Remove(deviceId);
            _pendingTransfers.RemoveAll(t => t.DeviceId == deviceId && t.ActiveTransferIds.Count == 0);
        }
        StateChanged?.Invoke(deviceId);
    }

    public void RevokePeer(string deviceId)
    {
        lock (_lock)
        {
            _peers.Remove(deviceId);
            var targets = _pendingTransfers.Where(t => t.DeviceId == deviceId).ToHashSet();
            _pendingTransfers.RemoveAll(t => t.DeviceId == deviceId);
            foreach (var transferId in _transferTargets
                .Where(pair => targets.Contains(pair.Value))
                .Select(pair => pair.Key)
                .ToList())
            {
                _transferTargets.Remove(transferId);
            }
        }
        StateChanged?.Invoke(deviceId);
    }

    public PhoneGalleryDeviceSnapshot GetSnapshot(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return new PhoneGalleryDeviceSnapshot(
                string.Empty, false, false, "none", "No device selected.", "all", null, string.Empty, "date_desc", [], [], false, false, null);
        }

        lock (_lock)
        {
            if (!_peers.TryGetValue(deviceId, out var peer))
            {
                return new PhoneGalleryDeviceSnapshot(
                    deviceId, false, false, "none", "Device is offline.", "all", null, string.Empty, "date_desc", [], [], false, false, null);
            }
            return new PhoneGalleryDeviceSnapshot(
                deviceId,
                peer.IsSupported,
                peer.AccessGranted,
                peer.AccessScope,
                peer.StatusMessage,
                peer.Collection,
                peer.AlbumId,
                peer.SearchQuery,
                peer.SortOrder,
                peer.Albums.ToList(),
                peer.Items.ToList(),
                peer.IsLoading,
                peer.HasMore,
                peer.ErrorMessage);
        }
    }

    public bool RequestAccessStatus(string deviceId)
    {
        string sessionId;
        lock (_lock)
        {
            if (_disposed || !_peers.TryGetValue(deviceId, out var peer) || !peer.IsSupported) return false;
            sessionId = peer.SessionId;
        }
        return _sendControlMessage(
            deviceId,
            sessionId,
            MessageTypes.PhoneGalleryAccessRequest,
            new PhoneGalleryAccessRequestPayload());
    }

    public bool RequestAlbums(string deviceId)
    {
        string sessionId;
        string requestId;
        lock (_lock)
        {
            if (_disposed || !_peers.TryGetValue(deviceId, out var peer) ||
                !peer.IsSupported || !peer.AccessGranted)
            {
                return false;
            }
            sessionId = peer.SessionId;
            requestId = NewRequestId();
            peer.ActiveAlbumsRequestId = requestId;
        }
        var sent = _sendControlMessage(
            deviceId,
            sessionId,
            MessageTypes.PhoneGalleryAlbumsRequest,
            new PhoneGalleryAlbumsRequestPayload(requestId));
        if (!sent)
        {
            lock (_lock)
            {
                if (_peers.TryGetValue(deviceId, out var peer) && peer.ActiveAlbumsRequestId == requestId)
                {
                    peer.ActiveAlbumsRequestId = null;
                    peer.ErrorMessage = "Could not request phone gallery albums.";
                }
            }
            StateChanged?.Invoke(deviceId);
        }
        return sent;
    }

    public bool ListMedia(
        string deviceId,
        string collection,
        string? albumId = null,
        string? searchQuery = null,
        string sortOrder = "date_desc",
        bool append = false)
    {
        if (!IsValidCollection(collection) ||
            albumId?.Length > 128 ||
            searchQuery?.Length > PhoneGalleryProtocolBounds.MaxSearchQueryLength ||
            !IsValidSortOrder(sortOrder))
        {
            SetError(deviceId, "The gallery filter or sort order is invalid.");
            return false;
        }

        string sessionId;
        string requestId;
        int offset;
        lock (_lock)
        {
            if (_disposed || !_peers.TryGetValue(deviceId, out var peer) ||
                !peer.IsSupported || !peer.AccessGranted)
            {
                return false;
            }
            if (collection == "album" && string.IsNullOrWhiteSpace(albumId))
            {
                peer.ErrorMessage = "Choose a gallery album.";
                StateChanged?.Invoke(deviceId);
                return false;
            }

            sessionId = peer.SessionId;
            requestId = NewRequestId();
            offset = append ? peer.Items.Count : 0;
            if (offset > PhoneGalleryProtocolBounds.MaxOffset)
            {
                peer.ErrorMessage = "The gallery has reached the supported page limit.";
                StateChanged?.Invoke(deviceId);
                return false;
            }
            peer.Collection = collection;
            peer.AlbumId = albumId;
            peer.SearchQuery = searchQuery?.Trim() ?? string.Empty;
            peer.SortOrder = sortOrder;
            peer.ActiveListRequestId = requestId;
            peer.ActiveListOffset = offset;
            peer.ActiveListAppends = append;
            peer.IsLoading = true;
            peer.ErrorMessage = null;
            peer.HasMore = append && peer.HasMore;
            if (!append) peer.Items.Clear();
        }
        StateChanged?.Invoke(deviceId);

        var payload = new PhoneGalleryListRequestPayload(
            collection,
            albumId,
            searchQuery?.Trim(),
            sortOrder,
            offset,
            PhoneGalleryProtocolBounds.MaxPageSize,
            requestId);
        var sent = _sendControlMessage(deviceId, sessionId, MessageTypes.PhoneGalleryListRequest, payload);
        if (!sent)
        {
            lock (_lock)
            {
                if (_peers.TryGetValue(deviceId, out var peer) && peer.ActiveListRequestId == requestId)
                {
                    peer.IsLoading = false;
                    peer.ErrorMessage = "Could not request phone gallery media.";
                }
            }
            StateChanged?.Invoke(deviceId);
        }
        return sent;
    }

    public bool LoadNextPage(string deviceId)
    {
        var snapshot = GetSnapshot(deviceId);
        if (!snapshot.HasMore || snapshot.IsLoading) return false;
        return ListMedia(deviceId, snapshot.Collection, snapshot.AlbumId, snapshot.SearchQuery, snapshot.SortOrder, append: true);
    }

    public byte[]? GetThumbnailBytes(string deviceId, string itemId)
    {
        lock (_lock)
        {
            if (!_peers.TryGetValue(deviceId, out var peer) || !peer.AccessGranted)
            {
                return null;
            }
            if (peer.ThumbnailCache.TryGetValue(itemId, out var cached)) return cached;
            return peer.Items.FirstOrDefault(item => item.Media.ItemId == itemId)?.ThumbnailBytes;
        }
    }

    public (bool Sent, string? ErrorMessage) RequestDownload(
        string deviceId,
        IReadOnlyList<string> itemIds,
        string destinationDirectory) =>
        RequestTransfer(deviceId, itemIds, destinationDirectory, "download");

    public (bool Sent, string? ErrorMessage) RequestPreview(string deviceId, string itemId) =>
        RequestTransfer(deviceId, [itemId], null, "preview");

    public (bool Sent, string? ErrorMessage) RequestShare(
        string deviceId,
        IReadOnlyList<string> itemIds) =>
        RequestTransfer(deviceId, itemIds, null, "share");

    private (bool Sent, string? ErrorMessage) RequestTransfer(
        string deviceId,
        IReadOnlyList<string> itemIds,
        string? destinationDirectory,
        string purpose)
    {
        if (itemIds.Count == 0 || itemIds.Count > PhoneGalleryProtocolBounds.MaxTransferItems)
        {
            return (false, $"Select between 1 and {PhoneGalleryProtocolBounds.MaxTransferItems} gallery items.");
        }
        if (purpose == "download" && string.IsNullOrWhiteSpace(destinationDirectory))
        {
            return (false, "Choose a destination folder.");
        }

        string sessionId;
        string batchId = Guid.NewGuid().ToString("N")[..12];
        string targetDirectory;
        string mediaType = string.Empty;
        var distinctItemIds = itemIds.Distinct(StringComparer.Ordinal).ToList();
        if (distinctItemIds.Any(id =>
                string.IsNullOrWhiteSpace(id) ||
                id.Length > 32 ||
                !id.All(char.IsAsciiDigit)))
        {
            return (false, "One or more selected gallery item IDs are invalid.");
        }
        PendingTransfer target;
        lock (_lock)
        {
            if (_disposed || !_peers.TryGetValue(deviceId, out var peer) ||
                !peer.IsSupported || !peer.AccessGranted)
            {
                return (false, "Phone gallery is unavailable or access has not been granted.");
            }
            if (purpose == "preview" && distinctItemIds.Count != 1)
            {
                return (false, "Select one photo or video to preview.");
            }
            if (purpose == "preview")
            {
                var selected = peer.Items.FirstOrDefault(item => item.Media.ItemId == distinctItemIds[0]);
                if (selected is null || selected.Media.MediaType is not ("image" or "video"))
                {
                    return (false, "The selected gallery item is no longer available.");
                }
                mediaType = selected.Media.MediaType;
            }
            sessionId = peer.SessionId;
            targetDirectory = purpose switch
            {
                "preview" => Path.Combine(PreviewRoot, batchId),
                "share" => Path.Combine(ShareRoot, batchId),
                _ => Path.GetFullPath(destinationDirectory!)
            };
            target = new PendingTransfer
            {
                DeviceId = deviceId,
                SessionId = sessionId,
                BatchId = batchId,
                Purpose = purpose,
                DestinationDirectory = targetDirectory,
                MediaType = mediaType,
                ItemId = distinctItemIds[0],
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            _pendingTransfers.Add(target);
            if (purpose == "preview") _previewDirectories.Add(targetDirectory);
        }

        try
        {
            Directory.CreateDirectory(targetDirectory);
        }
        catch (IOException ex)
        {
            RemovePendingTransfer(target);
            return (false, $"Could not prepare the gallery destination: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            RemovePendingTransfer(target);
            return (false, $"Could not access the gallery destination: {ex.Message}");
        }

        var request = new PhoneGalleryTransferRequestPayload(
            distinctItemIds,
            batchId,
            purpose);
        var sent = _sendControlMessage(deviceId, sessionId, MessageTypes.PhoneGalleryTransferRequest, request);
        if (!sent)
        {
            RemovePendingTransfer(target);
            return (false, "Could not send the gallery transfer request.");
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
            PruneExpiredTransfersLocked();
            var target = _pendingTransfers.FirstOrDefault(t =>
                t.DeviceId == snapshot.PeerDeviceId &&
                t.BatchId == snapshot.BatchId);
            if (target is null) return false;
            target.ExpectedFiles = Math.Max(target.ExpectedFiles, snapshot.BatchTotalFiles ?? 1);
            target.ActiveTransferIds.Add(snapshot.TransferId);
            _transferTargets[snapshot.TransferId] = target;
            destinationDirectory = target.DestinationDirectory;
            return true;
        }
    }

    public void OnTransferUpdated(FileTransferSnapshot snapshot)
    {
        if (snapshot.Direction != FileTransferDirection.AndroidToWindows) return;

        PhoneGalleryPreviewReadyEvent? previewEvent = null;
        PhoneGalleryShareReadyEvent? shareEvent = null;
        string? changedDeviceId = null;
        lock (_lock)
        {
            if (!_transferTargets.TryGetValue(snapshot.TransferId, out var target)) return;
            changedDeviceId = target.DeviceId;
            var terminal = snapshot.State is
                FileTransferState.Completed or
                FileTransferState.Failed or
                FileTransferState.Cancelled or
                FileTransferState.Rejected;
            if (!terminal)
            {
                if (_peers.TryGetValue(target.DeviceId, out var activePeer))
                {
                    var percent = snapshot.TotalBytes > 0
                        ? Math.Clamp(snapshot.BytesTransferred * 100d / snapshot.TotalBytes, 0, 100)
                        : 0;
                    var activity = target.Purpose switch
                    {
                        "preview" => "Loading original",
                        "share" => "Preparing selected media",
                        _ => "Downloading"
                    };
                    activePeer.StatusMessage = $"{activity}: {snapshot.FileName} ({percent:F0}%).";
                }
                else
                {
                    return;
                }
            }
            else
            {
                _transferTargets.Remove(snapshot.TransferId);
                target.ActiveTransferIds.Remove(snapshot.TransferId);
                target.TerminalCount++;
                if (snapshot.State == FileTransferState.Completed && !string.IsNullOrWhiteSpace(snapshot.FinalFilePath))
                {
                    target.CompletedPaths.Add(snapshot.FinalFilePath);
                }
                else
                {
                    target.FailedCount++;
                }
                var expected = Math.Max(target.ExpectedFiles, target.ActiveTransferIds.Count + target.TerminalCount);
                if (_peers.TryGetValue(target.DeviceId, out var peer))
                {
                    var verb = target.Purpose switch
                    {
                        "download" => "Downloaded",
                        "preview" => "Loaded",
                        _ => "Received"
                    };
                    peer.StatusMessage = target.TerminalCount < expected
                        ? $"{verb} {target.CompletedPaths.Count} of {expected} media item(s)."
                        : target.FailedCount == 0
                            ? $"{verb} {target.CompletedPaths.Count} media item(s)."
                            : $"{verb} {target.CompletedPaths.Count} of {expected} media item(s); {target.FailedCount} failed.";
                }
                if (target.TerminalCount >= expected)
                {
                    _pendingTransfers.Remove(target);
                    if (target.Purpose == "preview" && target.CompletedPaths.Count == 1)
                    {
                        previewEvent = new PhoneGalleryPreviewReadyEvent(
                            target.DeviceId,
                            target.CompletedPaths[0],
                            target.MediaType,
                            target.ItemId);
                    }
                    else if (target.Purpose == "share" && target.CompletedPaths.Count > 0)
                    {
                        shareEvent = new PhoneGalleryShareReadyEvent(target.DeviceId, target.CompletedPaths.ToList());
                    }
                    else if (target.Purpose == "preview")
                    {
                        if (_peers.TryGetValue(target.DeviceId, out var failedPeer))
                        {
                            failedPeer.ErrorMessage = "The original media transfer failed.";
                        }
                        _previewDirectories.Remove(target.DestinationDirectory);
                        TryDeleteOwnedDirectory(target.DestinationDirectory, PreviewRoot);
                    }
                }
            }
        }
        if (previewEvent is not null) PreviewReady?.Invoke(previewEvent);
        if (shareEvent is not null) ShareReady?.Invoke(shareEvent);
        if (changedDeviceId is not null) StateChanged?.Invoke(changedDeviceId);
    }

    public bool DeletePreviewFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (directory is null || !IsDirectChild(directory, PreviewRoot)) return false;
        try
        {
            if (File.Exists(fullPath)) File.Delete(fullPath);
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
            lock (_lock) _previewDirectories.Remove(directory);
            return true;
        }
        catch (IOException ex)
        {
            _log?.Invoke($"[PhoneGallery] Could not remove preview file: {ex.Message}");
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            _log?.Invoke($"[PhoneGallery] Could not remove preview file: {ex.Message}");
            return false;
        }
    }

    public void HandleIncomingControlMessage(string deviceId, string sessionId, string messageType, JsonElement? payload)
    {
        if (_disposed || payload is null) return;
        switch (messageType)
        {
            case MessageTypes.PhoneGalleryAccessStatus:
                HandleAccessStatus(deviceId, sessionId, payload.Value);
                break;
            case MessageTypes.PhoneGalleryListResponse:
                HandleListResponse(deviceId, sessionId, payload.Value);
                break;
            case MessageTypes.PhoneGalleryAlbumsResponse:
                HandleAlbumsResponse(deviceId, sessionId, payload.Value);
                break;
            case MessageTypes.PhoneGalleryThumbnailResponse:
                HandleThumbnailResponse(deviceId, sessionId, payload.Value);
                break;
            case MessageTypes.PhoneGalleryTransferResponse:
                HandleTransferResponse(deviceId, sessionId, payload.Value);
                break;
        }
    }

    private void HandleAccessStatus(string deviceId, string sessionId, JsonElement payload)
    {
        PhoneGalleryAccessStatusPayload? status;
        try { status = payload.Deserialize<PhoneGalleryAccessStatusPayload>(ProtocolJson.Options); }
        catch (JsonException ex)
        {
            _log?.Invoke($"[PhoneGallery] Invalid access status from {deviceId}: {ex.Message}");
            SetError(deviceId, "The phone returned an invalid gallery access status.", sessionId);
            return;
        }
        if (status is null || status.Scope is not ("none" or "partial" or "full")) return;
        var shouldLoad = false;
        lock (_lock)
        {
            if (!_peers.TryGetValue(deviceId, out var peer) || peer.SessionId != sessionId) return;
            peer.AccessGranted = status.Granted;
            peer.AccessScope = status.Scope;
            peer.StatusMessage = status.Message;
            peer.ErrorMessage = status.Granted ? null : status.Message ?? "Photo and video access is not allowed.";
            if (!status.Granted)
            {
                peer.Items.Clear();
                peer.Albums.Clear();
                peer.ThumbnailCache.Clear();
                peer.ThumbnailCacheOrder.Clear();
                peer.PendingThumbnailRequests.Clear();
                peer.HasMore = false;
                peer.IsLoading = false;
            }
            else
            {
                shouldLoad = peer.Items.Count == 0;
            }
        }
        StateChanged?.Invoke(deviceId);
        if (shouldLoad)
        {
            RequestAlbums(deviceId);
            ListMedia(deviceId, "all");
        }
    }

    private void HandleListResponse(string deviceId, string sessionId, JsonElement payload)
    {
        PhoneGalleryListResponsePayload? response;
        try { response = payload.Deserialize<PhoneGalleryListResponsePayload>(ProtocolJson.Options); }
        catch (JsonException ex)
        {
            _log?.Invoke($"[PhoneGallery] Invalid media listing from {deviceId}: {ex.Message}");
            SetError(deviceId, "The phone returned an invalid gallery listing.", sessionId);
            return;
        }
        if (response is null) return;
        lock (_lock)
        {
            if (!_peers.TryGetValue(deviceId, out var peer) || peer.SessionId != sessionId ||
                peer.ActiveListRequestId != response.RequestId)
            {
                return;
            }
            if (!IsValidListResponse(response, peer))
            {
                peer.IsLoading = false;
                peer.ErrorMessage = response.Success
                    ? "The phone returned an invalid gallery listing."
                    : response.Error ?? "Could not list phone media.";
                peer.ActiveListRequestId = null;
            }
            else
            {
                if (!response.Success)
                {
                    peer.IsLoading = false;
                    peer.ErrorMessage = response.Error ?? "Could not list phone media.";
                    peer.ActiveListRequestId = null;
                }
                else
                {
                    var newItems = response.Items
                        .Select(media => new PhoneGalleryMediaSnapshot(
                            media,
                            peer.ThumbnailCache.TryGetValue(media.ItemId, out var cached) ? cached : null))
                        .ToList();
                    if (peer.ActiveListAppends)
                    {
                        var known = peer.Items.Select(item => item.Media.ItemId).ToHashSet(StringComparer.Ordinal);
                        peer.Items.AddRange(newItems.Where(item => known.Add(item.Media.ItemId)));
                    }
                    else
                    {
                        peer.Items = newItems;
                    }
                    peer.HasMore = response.HasMore;
                    peer.IsLoading = false;
                    peer.ErrorMessage = null;
                    peer.ActiveListRequestId = null;
                }
            }
        }
        StateChanged?.Invoke(deviceId);
    }

    private void HandleAlbumsResponse(string deviceId, string sessionId, JsonElement payload)
    {
        PhoneGalleryAlbumsResponsePayload? response;
        try { response = payload.Deserialize<PhoneGalleryAlbumsResponsePayload>(ProtocolJson.Options); }
        catch (JsonException ex)
        {
            _log?.Invoke($"[PhoneGallery] Invalid album listing from {deviceId}: {ex.Message}");
            SetError(deviceId, "The phone returned an invalid album listing.", sessionId);
            return;
        }
        if (response is null) return;
        lock (_lock)
        {
            if (!_peers.TryGetValue(deviceId, out var peer) || peer.SessionId != sessionId ||
                peer.ActiveAlbumsRequestId != response.RequestId)
            {
                return;
            }
            peer.ActiveAlbumsRequestId = null;
            if (!response.Success)
            {
                peer.ErrorMessage = response.Error ?? "Could not list phone albums.";
            }
            else if (response.Albums.Count > PhoneGalleryProtocolBounds.MaxAlbums ||
                response.Albums.Any(album =>
                    string.IsNullOrWhiteSpace(album.AlbumId) ||
                    album.AlbumId.Length > 128 ||
                    string.IsNullOrWhiteSpace(album.Name) ||
                    album.Name.Length > 256 ||
                    album.ItemCount < 0 ||
                    album.CoverMediaType is not (null or "image" or "video")))
            {
                peer.ErrorMessage = "The phone returned invalid gallery album metadata.";
            }
            else
            {
                peer.Albums = response.Albums.ToList();
                peer.ErrorMessage = null;
            }
        }
        StateChanged?.Invoke(deviceId);
    }

    private void HandleThumbnailResponse(string deviceId, string sessionId, JsonElement payload)
    {
        PhoneGalleryThumbnailResponsePayload? response;
        try { response = payload.Deserialize<PhoneGalleryThumbnailResponsePayload>(ProtocolJson.Options); }
        catch (JsonException ex)
        {
            _log?.Invoke($"[PhoneGallery] Invalid thumbnail response from {deviceId}: {ex.Message}");
            return;
        }
        if (response is null) return;

        byte[]? imageBytes = null;
        if (!string.IsNullOrWhiteSpace(response.DataBase64))
        {
            if (response.DataBase64.Length <= ((PhoneGalleryProtocolBounds.MaxThumbnailBytes * 4 / 3) + 8) &&
                response.Width is > 0 and <= 256 &&
                response.Height is > 0 and <= 256)
            {
                try
                {
                    var decoded = Convert.FromBase64String(response.DataBase64);
                    if (decoded.Length <= PhoneGalleryProtocolBounds.MaxThumbnailBytes &&
                        decoded.Length >= 3 &&
                        decoded[0] == 0xFF && decoded[1] == 0xD8 && decoded[2] == 0xFF)
                    {
                        imageBytes = decoded;
                    }
                }
                catch (FormatException)
                {
                    imageBytes = null;
                }
            }
        }

        lock (_lock)
        {
            if (!_peers.TryGetValue(deviceId, out var peer) || peer.SessionId != sessionId ||
                !peer.PendingThumbnailRequests.TryGetValue(response.ItemId, out var expectedRequestId) ||
                expectedRequestId != response.RequestId)
            {
                return;
            }
            peer.PendingThumbnailRequests.Remove(response.ItemId);
            if (imageBytes is not null)
            {
                CacheThumbnail(peer, response.ItemId, imageBytes);
                var index = peer.Items.FindIndex(item => item.Media.ItemId == response.ItemId);
                if (index >= 0)
                {
                    peer.Items[index] = peer.Items[index] with { ThumbnailBytes = imageBytes };
                }
            }
        }
        StateChanged?.Invoke(deviceId);
    }

    private void HandleTransferResponse(string deviceId, string sessionId, JsonElement payload)
    {
        PhoneGalleryTransferResponsePayload? response;
        try { response = payload.Deserialize<PhoneGalleryTransferResponsePayload>(ProtocolJson.Options); }
        catch (JsonException ex)
        {
            _log?.Invoke($"[PhoneGallery] Invalid transfer response from {deviceId}: {ex.Message}");
            SetError(deviceId, "The phone returned an invalid media transfer response.", sessionId);
            return;
        }
        if (response is null) return;
        PendingTransfer? rejectedTarget = null;
        string? refreshCollection = null;
        string? refreshAlbumId = null;
        string? refreshSearchQuery = null;
        string? refreshSortOrder = null;
        lock (_lock)
        {
            if (!_peers.TryGetValue(deviceId, out var peer) || peer.SessionId != sessionId) return;
            var target = _pendingTransfers.FirstOrDefault(t =>
                t.DeviceId == deviceId && t.SessionId == sessionId && t.BatchId == response.BatchId);
            if (!response.Accepted && target is not null)
            {
                _pendingTransfers.Remove(target);
                rejectedTarget = target;
            }
            else if (response.Accepted && target is not null)
            {
                target.ExpectedFiles = response.QueuedCount;
            }
            peer.StatusMessage = response.Message;
            peer.ErrorMessage = response.Accepted ? null : response.Message ?? "Phone could not start the media transfer.";
            if (!response.Accepted && response.ErrorCode == ItemUnavailableErrorCode &&
                rejectedTarget?.Purpose != "preview")
            {
                refreshCollection = peer.Collection;
                refreshAlbumId = peer.AlbumId;
                refreshSearchQuery = peer.SearchQuery;
                refreshSortOrder = peer.SortOrder;
            }
        }
        if (rejectedTarget?.Purpose == "preview")
        {
            lock (_lock) _previewDirectories.Remove(rejectedTarget.DestinationDirectory);
            TryDeleteOwnedDirectory(rejectedTarget.DestinationDirectory, PreviewRoot);
        }
        StateChanged?.Invoke(deviceId);
        if (refreshCollection is not null)
        {
            ListMedia(deviceId, refreshCollection, refreshAlbumId, refreshSearchQuery, refreshSortOrder!);
        }
    }

    public bool RequestThumbnail(string deviceId, string itemId, string mediaType)
    {
        string sessionId;
        string requestId;
        lock (_lock)
        {
            if (_disposed || !_peers.TryGetValue(deviceId, out var peer) ||
                !peer.AccessGranted || peer.PendingThumbnailRequests.ContainsKey(itemId))
            {
                return false;
            }
            var item = peer.Items.FirstOrDefault(candidate => candidate.Media.ItemId == itemId);
            if (item is null ||
                item.Media.MediaType != mediaType ||
                item.ThumbnailBytes is not null ||
                peer.ThumbnailCache.ContainsKey(itemId))
            {
                return false;
            }
            sessionId = peer.SessionId;
            requestId = NewRequestId();
            peer.PendingThumbnailRequests[itemId] = requestId;
        }
        var sent = _sendControlMessage(
            deviceId,
            sessionId,
            MessageTypes.PhoneGalleryThumbnailRequest,
            new PhoneGalleryThumbnailRequestPayload(itemId, mediaType, requestId));
        if (!sent)
        {
            lock (_lock)
            {
                if (_peers.TryGetValue(deviceId, out var peer) &&
                    peer.PendingThumbnailRequests.TryGetValue(itemId, out var current) && current == requestId)
                {
                    peer.PendingThumbnailRequests.Remove(itemId);
                }
            }
        }
        return sent;
    }

    private static void CacheThumbnail(PeerState peer, string itemId, byte[] bytes)
    {
        if (!peer.ThumbnailCache.ContainsKey(itemId))
        {
            peer.ThumbnailCacheOrder.Enqueue(itemId);
        }
        peer.ThumbnailCache[itemId] = bytes;
        while (peer.ThumbnailCache.Count > MaxCachedThumbnailsPerPeer &&
               peer.ThumbnailCacheOrder.TryDequeue(out var oldest))
        {
            peer.ThumbnailCache.Remove(oldest);
            var index = peer.Items.FindIndex(item => item.Media.ItemId == oldest);
            if (index >= 0)
            {
                peer.Items[index] = peer.Items[index] with { ThumbnailBytes = null };
            }
        }
    }

    private bool IsValidListResponse(PhoneGalleryListResponsePayload response, PeerState peer)
    {
        if (response.Collection != peer.Collection ||
            !string.Equals(response.AlbumId, peer.AlbumId, StringComparison.Ordinal) ||
            response.Offset != peer.ActiveListOffset ||
            response.Items is null ||
            response.Items.Count > PhoneGalleryProtocolBounds.MaxPageSize ||
            string.IsNullOrEmpty(response.RequestId) ||
            response.RequestId.Length is < 1 or > 64 ||
            response.HasMore && response.Items.Count == 0)
        {
            return false;
        }
        foreach (var item in response.Items)
        {
            if (item is null ||
                string.IsNullOrWhiteSpace(item.ItemId) ||
                item.ItemId.Length > 32 ||
                !item.ItemId.All(char.IsAsciiDigit) ||
                item.DisplayName is null ||
                item.DisplayName.Length is < 1 or > 512 ||
                item.DisplayName.Any(char.IsControl) ||
                item.MediaType is not ("image" or "video") ||
                item.SizeBytes < 0 ||
                item.DateTakenMs < 0 ||
                item.DurationMs is < 0 ||
                item.Width is < 0 or > 100_000 ||
                item.Height is < 0 or > 100_000 ||
                item.AlbumId?.Length > 128 ||
                item.AlbumName?.Length > 256)
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsValidCollection(string collection) =>
        collection is "all" or "images" or "videos" or "camera" or "screenshots" or "album";

    private static bool IsValidSortOrder(string sortOrder) =>
        sortOrder is "date_desc" or "date_asc" or "name_asc" or "name_desc" or "size_asc" or "size_desc";

    private void SetError(string deviceId, string message, string? sessionId = null)
    {
        lock (_lock)
        {
            if (!_peers.TryGetValue(deviceId, out var peer) ||
                (sessionId is not null && peer.SessionId != sessionId))
            {
                return;
            }
            peer.ErrorMessage = message;
            peer.IsLoading = false;
        }
        StateChanged?.Invoke(deviceId);
    }

    private void RemovePendingTransfer(PendingTransfer target)
    {
        lock (_lock)
        {
            _pendingTransfers.Remove(target);
            _previewDirectories.Remove(target.DestinationDirectory);
        }
        if (target.Purpose == "preview") TryDeleteOwnedDirectory(target.DestinationDirectory, PreviewRoot);
    }

    private void PruneExpiredTransfersLocked()
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-10);
        var expired = _pendingTransfers
            .Where(target => target.CreatedAtUtc < cutoff && target.ActiveTransferIds.Count == 0)
            .ToList();
        foreach (var target in expired)
        {
            _pendingTransfers.Remove(target);
            if (target.Purpose == "preview")
            {
                _previewDirectories.Remove(target.DestinationDirectory);
                TryDeleteOwnedDirectory(target.DestinationDirectory, PreviewRoot);
            }
        }
    }

    private static string NewRequestId() => Guid.NewGuid().ToString("N")[..12];

    private static bool IsDirectChild(string directory, string root)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullDirectory = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(Path.GetDirectoryName(fullDirectory), fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteOwnedDirectory(string directory, string root)
    {
        if (!IsDirectChild(directory, root) || !Directory.Exists(directory)) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                File.Delete(file);
            }
            Directory.Delete(directory);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
        List<string> previewDirectories;
        lock (_lock)
        {
            _disposed = true;
            _peers.Clear();
            _pendingTransfers.Clear();
            _transferTargets.Clear();
            previewDirectories = _previewDirectories.ToList();
            _previewDirectories.Clear();
        }
        foreach (var directory in previewDirectories)
        {
            TryDeleteOwnedDirectory(directory, PreviewRoot);
        }
    }
}
