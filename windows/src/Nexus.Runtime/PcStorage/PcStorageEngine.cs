using System.Text.Json;
using Microsoft.AspNetCore.StaticFiles;
using Nexus.Core.Protocol;

namespace Nexus.Runtime.PcStorage;

public sealed class PcStorageEngine : IDisposable
{
    private static readonly TimeSpan BatchIdRetention = TimeSpan.FromMinutes(10);
    private static readonly FileExtensionContentTypeProvider ContentTypeProvider = new();
    private readonly Func<string, string, string, object, bool> _sendControlMessage;
    private readonly Func<string, IReadOnlyList<string>, string, int, StorageGrant, (int QueuedCount, IReadOnlyList<string> Errors)> _enqueueFiles;
    private readonly Func<string, string, StorageGrant> _authorize;
    private readonly Action<string>? _log;
    private readonly object _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _seenBatchIds = new(StringComparer.Ordinal);
    private bool _disposed;

    public PcStorageEngine(
        Func<string, string, string, object, bool> sendControlMessage,
        Func<string, IReadOnlyList<string>, string, int, StorageGrant, (int QueuedCount, IReadOnlyList<string> Errors)> enqueueFiles,
        Func<string, string, StorageGrant> authorize,
        Action<string>? log = null)
    {
        _sendControlMessage = sendControlMessage;
        _enqueueFiles = enqueueFiles;
        _authorize = authorize;
        _log = log;
    }

    public void HandleIncomingControlMessage(string deviceId, string sessionId, string messageType, JsonElement? payload)
    {
        if (payload is null || _disposed) return;

        var grant = _authorize(deviceId, sessionId);
        switch (messageType)
        {
            case MessageTypes.PcStorageListRequest:
            {
                PhoneStorageListRequestPayload? request;
                try { request = payload.Value.Deserialize<PhoneStorageListRequestPayload>(ProtocolJson.Options); }
                catch (JsonException ex)
                {
                    _log?.Invoke($"[PcStorage] Invalid listing request from {deviceId}: {ex.GetType().Name}");
                    return;
                }
                if (request is null || request.Path is null || !IsValidRequestId(request.RequestId))
                {
                    _log?.Invoke($"[PcStorage] Rejected listing request with an invalid request ID from {deviceId}.");
                    return;
                }
                _ = Task.Run(() => ProcessListingRequest(deviceId, sessionId, request, grant));
                break;
            }

            case MessageTypes.PcStorageDownloadRequest:
            {
                PhoneStorageDownloadRequestPayload? request;
                try { request = payload.Value.Deserialize<PhoneStorageDownloadRequestPayload>(ProtocolJson.Options); }
                catch (JsonException ex)
                {
                    _log?.Invoke($"[PcStorage] Invalid download request from {deviceId}: {ex.GetType().Name}");
                    return;
                }
                if (request is null)
                {
                    _log?.Invoke($"[PcStorage] Rejected an empty download request from {deviceId}.");
                    return;
                }
                _ = Task.Run(() => ProcessDownloadRequest(deviceId, sessionId, request, grant));
                break;
            }
        }
    }

    private void ProcessListingRequest(string deviceId, string sessionId, PhoneStorageListRequestPayload request, StorageGrant grant)
    {
        try
        {
            IReadOnlyList<PhoneStorageEntryPayload> entries;
            string? parentPath;
            if (!grant.Access.Enabled)
            {
                SendListFailure(deviceId, sessionId, request.RequestId!, "PC storage access is disabled.", "storage_disabled");
                return;
            }
            if (string.IsNullOrEmpty(request.Path))
            {
                entries = BuildDriveEntries(grant);
                parentPath = null;
            }
            else
            {
                var fullPath = grant.Resolve(request.Path);
                using var pin = grant.Pin(fullPath);
                if (pin is null || fullPath is null || !Directory.Exists(fullPath))
                {
                    SendListFailure(deviceId, sessionId, request.RequestId!, "Access denied.", "permission_denied");
                    return;
                }
                var parent = Path.GetDirectoryName(request.Path);
                parentPath = parent?.Length > 3 ? parent : null;
                var directoryEntries = BuildDirectoryEntries(new DirectoryInfo(fullPath), request.Path, grant);
                if (directoryEntries is null)
                {
                    SendListFailure(deviceId, sessionId, request.RequestId!, "This folder contains too many entries to display.");
                    return;
                }
                entries = directoryEntries;
            }

            var chunks = SplitEntries(request.Path, parentPath, request.RequestId!, entries);
            if (chunks is null)
            {
                SendListFailure(deviceId, sessionId, request.RequestId!, "This folder contains too many entries to display.");
                return;
            }

            for (var index = 0; index < chunks.Count; index++)
            {
                if (grant.Token.IsCancellationRequested || !Send(deviceId, sessionId, MessageTypes.PcStorageListResponse,
                        new PhoneStorageListResponsePayload(
                            request.Path,
                            parentPath,
                            chunks[index],
                            RequestId: request.RequestId,
                            ChunkIndex: index,
                            TotalChunks: chunks.Count)))
                {
                    _log?.Invoke($"[PcStorage] Could not send listing response to {deviceId}.");
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[PcStorage] Listing failed for {deviceId}: {ex.GetType().Name}");
            SendListFailure(deviceId, sessionId, request.RequestId!, "Could not read this folder. Check Windows access permissions and try again.");
        }
    }

    private void ProcessDownloadRequest(string deviceId, string sessionId, PhoneStorageDownloadRequestPayload request, StorageGrant grant)
    {
        if (!grant.Access.Enabled)
        {
            SendDownloadResponse(deviceId, sessionId, request, false, "PC storage access is disabled.", 0, "storage_disabled");
            return;
        }
        var batchId = request.BatchId;
        if (!IsValidBatchId(batchId) || !TryClaimBatchId(deviceId, batchId!))
        {
            SendDownloadResponse(deviceId, sessionId, request, false, "The download request is invalid or has already been processed.", 0);
            return;
        }

        var requestedPaths = request.Paths ?? [request.Path];
        if (requestedPaths.Count == 0 || requestedPaths.Count > PhoneStorageProtocolBounds.MaxDownloadPathsPerRequest ||
            requestedPaths.Any(string.IsNullOrWhiteSpace))
        {
            SendDownloadResponse(deviceId, sessionId, request, false, "Select between 1 and 128 files or folders.", 0);
            return;
        }

        var safePaths = new List<string>(requestedPaths.Count);
        foreach (var path in requestedPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var fullPath = grant.Resolve(path);
            if (fullPath is null)
            {
                SendDownloadResponse(deviceId, sessionId, request, false, "Access denied.", 0, "permission_denied");
                return;
            }
            safePaths.Add(fullPath);
        }

        try
        {
            var (queuedCount, _) = _enqueueFiles(
                deviceId,
                safePaths,
                batchId!,
                PhoneStorageProtocolBounds.MaxRecursiveItems, grant);
            var accepted = queuedCount > 0;
            var message = accepted ? $"Queued {queuedCount} item(s) for transfer." : "No readable files were found.";
            SendDownloadResponse(deviceId, sessionId, request, accepted, message, queuedCount);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[PcStorage] Could not queue files for {deviceId}: {ex.GetType().Name}");
            SendDownloadResponse(deviceId, sessionId, request, false, "Could not queue these files for transfer.", 0);
        }
    }

    private static IReadOnlyList<PhoneStorageEntryPayload> BuildDriveEntries(StorageGrant grant)
    {
        var entries = new List<PhoneStorageEntryPayload>();
        foreach (var folder in grant.Access.Folders)
        {
            using var pin = grant.Pin(folder.Path);
            if (pin is not null && Directory.Exists(folder.Path))
                entries.Add(new(folder.Name, folder.Alias, true, CanWrite: false));
        }
        return entries;
    }

    private static IReadOnlyList<PhoneStorageEntryPayload>? BuildDirectoryEntries(DirectoryInfo directory, string alias, StorageGrant grant)
    {
        var entries = new List<PhoneStorageEntryPayload>();
        foreach (var path in Directory.EnumerateFileSystemEntries(directory.FullName))
        {
            if (entries.Count >= PhoneStorageProtocolBounds.MaxEntriesPerChunk * PhoneStorageProtocolBounds.MaxDirectoryChunks) return null;
            if (grant.Token.IsCancellationRequested) return null;
            using var pin = grant.Pin(path);
            if (pin is null) continue;
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0) continue;

            var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(name)) continue;
            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            var size = isDirectory ? 0L : new FileInfo(path).Length;
            var modified = ToUnixMilliseconds(File.GetLastWriteTimeUtc(path));
            ContentTypeProvider.TryGetContentType(name, out var mimeType);
            entries.Add(new PhoneStorageEntryPayload(
                name,
                Path.Combine(alias, name),
                isDirectory,
                size,
                modified,
                mimeType,
                CanRead: true,
                CanWrite: false));
        }
        return entries.OrderByDescending(entry => entry.IsDirectory)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private List<IReadOnlyList<PhoneStorageEntryPayload>>? SplitEntries(
        string path,
        string? parentPath,
        string requestId,
        IReadOnlyList<PhoneStorageEntryPayload> entries)
    {
        var chunks = new List<IReadOnlyList<PhoneStorageEntryPayload>>();
        var current = new List<PhoneStorageEntryPayload>();
        foreach (var entry in entries)
        {
            if (chunks.Count >= PhoneStorageProtocolBounds.MaxDirectoryChunks) return null;
            current.Add(entry);
            if (current.Count <= PhoneStorageProtocolBounds.MaxEntriesPerChunk &&
                PayloadSize(path, parentPath, requestId, current) <= PhoneStorageProtocolBounds.MaxListResponsePayloadBytes)
                continue;

            current.RemoveAt(current.Count - 1);
            if (current.Count == 0) return null;
            chunks.Add(current.ToList());
            current = [entry];
            if (PayloadSize(path, parentPath, requestId, current) > PhoneStorageProtocolBounds.MaxListResponsePayloadBytes)
                return null;
        }

        if (current.Count > 0 || chunks.Count == 0)
            chunks.Add(current.ToList());
        return chunks.Count <= PhoneStorageProtocolBounds.MaxDirectoryChunks ? chunks : null;
    }

    private static int PayloadSize(string path, string? parentPath, string requestId, IReadOnlyList<PhoneStorageEntryPayload> entries) =>
        JsonSerializer.SerializeToUtf8Bytes(
            new PhoneStorageListResponsePayload(path, parentPath, entries, RequestId: requestId),
            ProtocolJson.Options).Length;

    private bool TryClaimBatchId(string deviceId, string batchId)
    {
        lock (_lock)
        {
            var cutoff = DateTimeOffset.UtcNow - BatchIdRetention;
            foreach (var expired in _seenBatchIds.Where(pair => pair.Value < cutoff).Select(pair => pair.Key).ToList())
                _seenBatchIds.Remove(expired);
            var key = $"{deviceId}:{batchId}";
            if (_seenBatchIds.ContainsKey(key)) return false;
            if (_seenBatchIds.Count >= 1024)
            {
                var oldest = _seenBatchIds.MinBy(pair => pair.Value).Key;
                if (oldest is not null) _seenBatchIds.Remove(oldest);
            }
            _seenBatchIds[key] = DateTimeOffset.UtcNow;
            return true;
        }
    }

    private static bool IsValidRequestId(string? requestId) =>
        !string.IsNullOrWhiteSpace(requestId) &&
        requestId.Length <= 64 &&
        requestId.All(character => char.IsLetterOrDigit(character) || character is '-' or '_');

    private static bool IsValidBatchId(string? batchId) => IsValidRequestId(batchId);

    private void SendListFailure(string deviceId, string sessionId, string requestId, string error, string? code = null)
    {
        Send(deviceId, sessionId, MessageTypes.PcStorageListResponse,
            new PhoneStorageListResponsePayload("", null, [], Success: false, Error: error, RequestId: requestId, ErrorCode: code));
    }

    private void SendDownloadResponse(
        string deviceId,
        string sessionId,
        PhoneStorageDownloadRequestPayload request,
        bool accepted,
        string message,
        int queuedCount,
        string? errorCode = null)
    {
        Send(deviceId, sessionId, MessageTypes.PcStorageDownloadResponse,
            new PhoneStorageDownloadResponsePayload(
                "",
                accepted,
                message,
                request.BatchId,
                queuedCount,
                errorCode));
    }

    private bool Send(string deviceId, string sessionId, string messageType, object payload)
    {
        if (_disposed) return false;
        return _sendControlMessage(deviceId, sessionId, messageType, payload);
    }

    private static long ToUnixMilliseconds(DateTime utc) =>
        new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _seenBatchIds.Clear();
        }
    }
}
