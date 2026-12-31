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
    byte[] Bytes,
    CancellationToken Cancellation,
    string ItemId);

public sealed record PhoneGalleryShareReadyEvent(
    string DeviceId,
    IReadOnlyList<string> LocalPaths);

public sealed class PhoneGalleryEngine : IDisposable
{
    private sealed class PreviewBuffer(string itemId, string requestId) : IDisposable
    {
        public string ItemId => itemId;
        public string RequestId => requestId;
        public TaskCompletionSource<byte[]>? Video { get; init; }
        public bool Complete;
        public int Next;
        public int Count;
        public MemoryStream Bytes { get; set; } = new();
        public CancellationTokenSource Cancellation { get; } = new();
        public void Dispose()
        {
            if (Cancellation.IsCancellationRequested) return;
            Cancellation.Cancel();
            Cancellation.Dispose();
            Bytes.Dispose();
        }
    }

    private sealed class PeerState
    {
        public string SessionId { get; set; } = string.Empty;
        public PreviewBuffer? Preview;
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
        public LinkedList<string> ThumbnailCacheOrder { get; } = new();
    }

    private sealed class PendingTransfer
    {
        public required string DeviceId { get; init; }
        public required string SessionId { get; init; }
        public required string BatchId { get; init; }
        public required string Purpose { get; init; }
        public required string DestinationDirectory { get; init; }
        public required List<string> ItemIds { get; init; }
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
    private bool _disposed;

    private static readonly string ShareRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nexus",
        "PhoneGalleryShare");
    private readonly int _thumbnailLimit;
    private const string ItemUnavailableErrorCode = "item_unavailable";

    public event Action<string>? StateChanged;
    public event Action<(string Device, string Item)>? ThumbnailChanged;
    public event Action<PhoneGalleryPreviewReadyEvent>? PreviewReady;
    public event Action<PhoneGalleryShareReadyEvent>? ShareReady;

    public PhoneGalleryEngine(
        Func<string, string, string, object, bool> sendControlMessage,
        Action<string>? log = null, int thumbnailLimit = 96)
    {
        _sendControlMessage = sendControlMessage;
        _log = log;
        _thumbnailLimit = Math.Clamp(thumbnailLimit, 1, 256);
    }

    public void OnPeerConnected(string deviceId, IReadOnlyList<string> capabilities, string sessionId)
    {
        var supported = capabilities.Contains(Capabilities.PhoneGalleryV1, StringComparer.Ordinal);
        lock (_lock)
        {
            if (_disposed) return;
            if (_peers.TryGetValue(deviceId, out var previous) && previous.SessionId == sessionId) return;
            previous?.Preview?.Dispose();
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
            if (_peers.Remove(deviceId, out var previous)) previous.Preview?.Dispose();
            _pendingTransfers.RemoveAll(t => t.DeviceId == deviceId && t.ActiveTransferIds.Count == 0);
        }
        StateChanged?.Invoke(deviceId);
    }

    public void RevokePeer(string deviceId)
    {
        lock (_lock)
        {
            if (_peers.Remove(deviceId, out var previous)) previous.Preview?.Dispose();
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
            if (peer.ThumbnailCache.TryGetValue(itemId, out var cached))
            {
                peer.ThumbnailCacheOrder.Remove(itemId);
                peer.ThumbnailCacheOrder.AddLast(itemId);
                return cached;
            }
            return peer.Items.FirstOrDefault(item => item.Media.ItemId == itemId)?.ThumbnailBytes;
        }
    }

    public (bool Sent, string? ErrorMessage) RequestDownload(
        string deviceId,
        IReadOnlyList<string> itemIds,
        string destinationDirectory) =>
        RequestTransfer(deviceId, itemIds, destinationDirectory, "download");

    public (bool Sent, string? ErrorMessage) RequestPreview(string deviceId, string itemId, int size = 1600)
    {
        CancelImage(deviceId);
        lock (_lock)
        {
            if (!_peers.TryGetValue(deviceId, out var peer) || !peer.AccessGranted ||
                !peer.Items.Any(item => item.Media.ItemId == itemId && item.Media.MediaType == "image"))
                return (false, "Preview unavailable. Use Download to save the original video or photo.");
            var preview = peer.Preview = new(itemId, NewRequestId());
            if (_sendControlMessage(deviceId, peer.SessionId, MessageTypes.PhoneGalleryThumbnailRequest,
                new PhoneGalleryThumbnailRequestPayload(itemId, "image", preview.RequestId, size)))
            {
                _ = ExpirePreviewAsync(deviceId, preview, preview.Cancellation.Token);
                return (true, null);
            }
            preview.Dispose();
            peer.Preview = null;
            return (false, "Could not request a preview.");
        }
    }

    public Stream? OpenVideo(string deviceId, string itemId)
    {
        CancelImage(deviceId);
        lock (_lock)
        {
            if (!_peers.TryGetValue(deviceId, out var peer) || !peer.AccessGranted) return null;
            var media = peer.Items.FirstOrDefault(i => i.Media.ItemId == itemId)?.Media;
            if (media is not { MediaType: "video", SizeBytes: > 0 }) return null;
            return new GalleryVideoStream(media.SizeBytes, (offset, count, ct) =>
                ReadVideoAsync(deviceId, peer, itemId, offset, count, ct));
        }
    }

    private async Task<byte[]> ReadVideoAsync(string device, PeerState owner, string item, long offset, int count, CancellationToken ct)
    {
        var result = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var range = new PreviewBuffer(item, NewRequestId()) { Video = result };
        var token = range.Cancellation.Token;
        lock (_lock)
        {
            if (!_peers.TryGetValue(device, out var peer) || peer != owner || !peer.AccessGranted ||
                peer.Preview is not null || ct.IsCancellationRequested) throw new OperationCanceledException();
            peer.Preview = range;
        }
        try
        {
            if (!_sendControlMessage(device, owner.SessionId, MessageTypes.PhoneGalleryThumbnailRequest,
                new PhoneGalleryThumbnailRequestPayload(item, "video", range.RequestId, VideoOffset: offset, VideoCount: count)))
                throw new IOException();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, ct);
            var bytes = await result.Task.WaitAsync(TimeSpan.FromSeconds(15), linked.Token).ConfigureAwait(false);
            return bytes.Length == count ? bytes : throw new IOException();
        }
        finally
        {
            lock (_lock)
            {
                if (owner.Preview == range) owner.Preview = null;
            }
        }
    }

    private async Task ExpirePreviewAsync(string deviceId, PreviewBuffer preview, CancellationToken token)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(20), token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        lock (_lock)
        {
            if (token.IsCancellationRequested || preview.Complete) return;
            preview.Complete = true;
            preview.Bytes.Dispose();
            preview.Bytes = new();
        }
        PreviewReady?.Invoke(new(deviceId, [], token, preview.ItemId));
    }

    public void CancelImage(string deviceId, string? thumbnailId = null)
    {
        lock (_lock)
        {
            if (!_peers.TryGetValue(deviceId, out var peer)) return;
            string id;
            string request;
            if (thumbnailId is null && peer.Preview is { } preview)
            {
                id = preview.ItemId;
                request = preview.RequestId;
                preview.Dispose();
                peer.Preview = null;
            }
            else if (thumbnailId is not null && peer.PendingThumbnailRequests.Remove(thumbnailId, out var pending))
            {
                id = thumbnailId;
                request = pending;
            }
            else return;
            _sendControlMessage(deviceId, peer.SessionId, MessageTypes.PhoneGalleryThumbnailRequest,
                new PhoneGalleryThumbnailRequestPayload(id, "image", request, Cancel: true));
        }
    }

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
            PruneExpiredTransfersLocked();
            if (purpose == "download" && _pendingTransfers.Any(t => t.DeviceId == deviceId &&
                t.Purpose == purpose && t.ItemIds.Intersect(distinctItemIds).Any()))
                return (false, "A selected item is already downloading.");
            sessionId = peer.SessionId;
            targetDirectory = purpose switch
            {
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
                ItemIds = distinctItemIds,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            _pendingTransfers.Add(target);
        }

        try
        {
            Directory.CreateDirectory(targetDirectory);
        }
        catch (IOException ex)
        {
            RemovePendingTransfer(target);
            return (false, $"Could not prepare the gallery destination: {ex.GetType().Name}");
        }
        catch (UnauthorizedAccessException ex)
        {
            RemovePendingTransfer(target);
            return (false, $"Could not access the gallery destination: {ex.GetType().Name}");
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
                _peers.TryGetValue(t.DeviceId, out var peer) && peer.SessionId == t.SessionId &&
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

        PhoneGalleryShareReadyEvent? shareEvent = null;
        string? changedDeviceId = null;
        lock (_lock)
        {
            if (!_transferTargets.TryGetValue(snapshot.TransferId, out var target)) return;
            if (!_peers.TryGetValue(target.DeviceId, out var owner) || owner.SessionId != target.SessionId)
            {
                _transferTargets.Remove(snapshot.TransferId);
                _pendingTransfers.Remove(target);
                return;
            }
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
                    if (target.Purpose == "share" && target.CompletedPaths.Count > 0)
                    {
                        shareEvent = new PhoneGalleryShareReadyEvent(target.DeviceId, target.CompletedPaths.ToList());
                    }
                }
            }
        }
        if (shareEvent is not null) ShareReady?.Invoke(shareEvent);
        if (changedDeviceId is not null) StateChanged?.Invoke(changedDeviceId);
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
            _log?.Invoke($"[PhoneGallery] Invalid access status from {deviceId}: {ex.GetType().Name}");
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
                peer.Preview?.Dispose();
                peer.Preview = null;
                peer.ThumbnailCache.Clear();
                peer.ThumbnailCacheOrder.Clear();
                peer.ActiveListRequestId = null;
                peer.ActiveAlbumsRequestId = null;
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
            _log?.Invoke($"[PhoneGallery] Invalid media listing from {deviceId}: {ex.GetType().Name}");
            SetError(deviceId, "The phone returned an invalid gallery listing.", sessionId);
            return;
        }
        if (response is null) return;
        lock (_lock)
        {
            if (!_peers.TryGetValue(deviceId, out var peer) || peer.SessionId != sessionId ||
                !peer.AccessGranted || peer.ActiveListRequestId is null || peer.ActiveListRequestId != response.RequestId)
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
            _log?.Invoke($"[PhoneGallery] Invalid album listing from {deviceId}: {ex.GetType().Name}");
            SetError(deviceId, "The phone returned an invalid album listing.", sessionId);
            return;
        }
        if (response is null) return;
        lock (_lock)
        {
            if (!_peers.TryGetValue(deviceId, out var peer) || peer.SessionId != sessionId ||
                !peer.AccessGranted || peer.ActiveAlbumsRequestId is null || peer.ActiveAlbumsRequestId != response.RequestId)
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
            _log?.Invoke($"[PhoneGallery] Invalid thumbnail response from {deviceId}: {ex.GetType().Name}");
            return;
        }
        if (response is null) return;
        if (string.IsNullOrEmpty(response.ItemId)) return;
        PhoneGalleryPreviewReadyEvent? ready = null;
        lock (_lock)
        {
            if (!_peers.TryGetValue(deviceId, out var current) || current.SessionId != sessionId || !current.AccessGranted) return;
            if (current.Preview is { } preview && preview.RequestId == response.RequestId)
            {
                if (preview.Complete) return;
                var valid = preview.ItemId == response.ItemId && response.TotalChunks is >= 1 and <= 256 &&
                    response.ChunkIndex == preview.Next && (preview.Next == 0 || preview.Count == response.TotalChunks) &&
                    response.DataBase64 is { Length: > 0 and <= 10924 };
                if (valid)
                {
                    Span<byte> chunk = stackalloc byte[8192];
                    valid = Convert.TryFromBase64String(response.DataBase64!, chunk, out var written) && written > 0;
                    if (valid)
                    {
                        preview.Bytes.Write(chunk[..written]);
                        preview.Count = response.TotalChunks;
                        if (++preview.Next < preview.Count) return;
                    }
                }
                preview.Complete = true;
                if (preview.Video is { } video)
                {
                    video.TrySetResult(valid && response.MimeType == "application/octet-stream" ? preview.Bytes.ToArray() : []);
                    return;
                }
                ready = new(deviceId, valid ? preview.Bytes.ToArray() : [], preview.Cancellation.Token, preview.ItemId);
                preview.Bytes.Dispose();
                preview.Bytes = new();
            }
        }
        if (ready is not null)
        {
            PreviewReady?.Invoke(ready);
            return;
        }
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
        ThumbnailChanged?.Invoke((deviceId, response.ItemId));
    }

    private void HandleTransferResponse(string deviceId, string sessionId, JsonElement payload)
    {
        PhoneGalleryTransferResponsePayload? response;
        try { response = payload.Deserialize<PhoneGalleryTransferResponsePayload>(ProtocolJson.Options); }
        catch (JsonException ex)
        {
            _log?.Invoke($"[PhoneGallery] Invalid transfer response from {deviceId}: {ex.GetType().Name}");
            SetError(deviceId, "The phone returned an invalid media transfer response.", sessionId);
            return;
        }
        if (response is null) return;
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
            }
            else if (response.Accepted && target is not null)
            {
                target.ExpectedFiles = response.QueuedCount;
            }
            peer.StatusMessage = response.Message;
            peer.ErrorMessage = response.Accepted ? null : response.Message ?? "Phone could not start the media transfer.";
            if (!response.Accepted && response.ErrorCode == ItemUnavailableErrorCode)
            {
                refreshCollection = peer.Collection;
                refreshAlbumId = peer.AlbumId;
                refreshSearchQuery = peer.SearchQuery;
                refreshSortOrder = peer.SortOrder;
            }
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

    private void CacheThumbnail(PeerState peer, string itemId, byte[] bytes)
    {
        if (!peer.ThumbnailCache.ContainsKey(itemId))
        {
            peer.ThumbnailCacheOrder.AddLast(itemId);
        }
        peer.ThumbnailCache[itemId] = bytes;
        while (peer.ThumbnailCache.Count > _thumbnailLimit &&
               peer.ThumbnailCacheOrder.First is { Value: var oldest })
        {
            peer.ThumbnailCacheOrder.RemoveFirst();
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
        }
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
        }
    }

    private static string NewRequestId() => Guid.NewGuid().ToString("N")[..12];
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            foreach (var peer in _peers.Values) peer.Preview?.Dispose();
            _peers.Clear();
            _pendingTransfers.Clear();
            _transferTargets.Clear();
        }
    }
}
