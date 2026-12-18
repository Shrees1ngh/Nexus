using System.Security;
using System.Text.Json;
using Microsoft.AspNetCore.StaticFiles;
using Nexus.Core.Protocol;

namespace Nexus.Runtime.PcStorage;

public sealed class PcStorageEngine : IDisposable
{
    private static readonly TimeSpan BatchIdRetention = TimeSpan.FromMinutes(10);
    private static readonly FileExtensionContentTypeProvider ContentTypeProvider = new();
    private readonly Func<string, string, string, object, bool> _sendControlMessage;
    private readonly Func<string, IReadOnlyList<string>, string, int, (int QueuedCount, IReadOnlyList<string> Errors)> _enqueueFiles;
    private readonly Func<IReadOnlyList<string>> _getRoots;
    private readonly Action<string>? _log;
    private readonly object _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _seenBatchIds = new(StringComparer.Ordinal);
    private bool _disposed;

    public PcStorageEngine(
        Func<string, string, string, object, bool> sendControlMessage,
        Func<string, IReadOnlyList<string>, string, int, (int QueuedCount, IReadOnlyList<string> Errors)> enqueueFiles,
        Func<IReadOnlyList<string>>? getRoots = null,
        Action<string>? log = null)
    {
        _sendControlMessage = sendControlMessage;
        _enqueueFiles = enqueueFiles;
        _getRoots = getRoots ?? GetAccessibleDriveRoots;
        _log = log;
    }

    public void HandleIncomingControlMessage(string deviceId, string sessionId, string messageType, JsonElement? payload)
    {
        if (payload is null || _disposed) return;

        switch (messageType)
        {
            case MessageTypes.PcStorageListRequest:
            {
                PhoneStorageListRequestPayload? request;
                try { request = payload.Value.Deserialize<PhoneStorageListRequestPayload>(ProtocolJson.Options); }
                catch (JsonException ex)
                {
                    _log?.Invoke($"[PcStorage] Invalid listing request from {deviceId}: {ex.Message}");
                    return;
                }
                if (request is null || !IsValidRequestId(request.RequestId))
                {
                    _log?.Invoke($"[PcStorage] Rejected listing request with an invalid request ID from {deviceId}.");
                    return;
                }
                _ = Task.Run(() => ProcessListingRequest(deviceId, sessionId, request));
                break;
            }

            case MessageTypes.PcStorageDownloadRequest:
            {
                PhoneStorageDownloadRequestPayload? request;
                try { request = payload.Value.Deserialize<PhoneStorageDownloadRequestPayload>(ProtocolJson.Options); }
                catch (JsonException ex)
                {
                    _log?.Invoke($"[PcStorage] Invalid download request from {deviceId}: {ex.Message}");
                    return;
                }
                if (request is null)
                {
                    _log?.Invoke($"[PcStorage] Rejected an empty download request from {deviceId}.");
                    return;
                }
                _ = Task.Run(() => ProcessDownloadRequest(deviceId, sessionId, request));
                break;
            }
        }
    }

    private void ProcessListingRequest(string deviceId, string sessionId, PhoneStorageListRequestPayload request)
    {
        try
        {
            IReadOnlyList<PhoneStorageEntryPayload> entries;
            string? parentPath;
            if (string.IsNullOrEmpty(request.Path))
            {
                entries = BuildDriveEntries();
                parentPath = null;
            }
            else
            {
                if (!TryResolvePath(request.Path, requireDirectory: true, out var fullPath, out var root, out var error))
                {
                    SendListFailure(deviceId, sessionId, request.Path, request.RequestId!, error);
                    return;
                }
                var directoryInfo = new DirectoryInfo(fullPath);
                parentPath = directoryInfo.Parent?.FullName;
                var directoryEntries = BuildDirectoryEntries(directoryInfo);
                if (directoryEntries is null)
                {
                    SendListFailure(deviceId, sessionId, request.Path, request.RequestId!, "This folder contains too many entries to display.");
                    return;
                }
                entries = directoryEntries;
                if (parentPath is not null && IsSamePath(parentPath, root))
                    parentPath = root;
            }

            var chunks = SplitEntries(request.Path, parentPath, request.RequestId!, entries);
            if (chunks is null)
            {
                SendListFailure(deviceId, sessionId, request.Path, request.RequestId!, "This folder contains too many entries to display.");
                return;
            }

            for (var index = 0; index < chunks.Count; index++)
            {
                if (!Send(deviceId, sessionId, MessageTypes.PcStorageListResponse,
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
            _log?.Invoke($"[PcStorage] Listing failed for {deviceId}: {ex}");
            SendListFailure(deviceId, sessionId, request.Path, request.RequestId!, "Could not read this folder. Check Windows access permissions and try again.");
        }
    }

    private void ProcessDownloadRequest(string deviceId, string sessionId, PhoneStorageDownloadRequestPayload request)
    {
        var batchId = request.BatchId;
        if (!IsValidBatchId(batchId) || !TryClaimBatchId(deviceId, batchId!))
        {
            SendDownloadResponse(deviceId, sessionId, request, false, "The download request is invalid or has already been processed.", 0);
            return;
        }

        var requestedPaths = (request.Paths ?? [request.Path])
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (requestedPaths is null || requestedPaths.Count == 0 || requestedPaths.Count > PhoneStorageProtocolBounds.MaxDownloadPathsPerRequest)
        {
            SendDownloadResponse(deviceId, sessionId, request, false, "Select between 1 and 128 files or folders.", 0);
            return;
        }

        var safePaths = new List<string>(requestedPaths.Count);
        foreach (var path in requestedPaths)
        {
            if (!TryResolvePath(path, requireDirectory: null, out var fullPath, out _, out var error))
            {
                SendDownloadResponse(deviceId, sessionId, request, false, error, 0);
                return;
            }
            safePaths.Add(fullPath);
        }

        try
        {
            var (queuedCount, errors) = _enqueueFiles(
                deviceId,
                safePaths,
                batchId!,
                PhoneStorageProtocolBounds.MaxRecursiveItems);
            var accepted = queuedCount > 0;
            var message = accepted
                ? errors.Count == 0
                    ? $"Queued {queuedCount} item(s) for transfer."
                    : $"Queued {queuedCount} item(s). Some items were skipped: {string.Join("; ", errors.Take(3))}"
                : errors.Count > 0
                    ? string.Join("; ", errors.Take(3))
                    : "No readable files were found.";
            SendDownloadResponse(deviceId, sessionId, request, accepted, message, queuedCount);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[PcStorage] Could not queue files for {deviceId}: {ex}");
            SendDownloadResponse(deviceId, sessionId, request, false, "Could not queue these files for transfer.", 0);
        }
    }

    private IReadOnlyList<PhoneStorageEntryPayload> BuildDriveEntries()
    {
        var entries = new List<PhoneStorageEntryPayload>();
        foreach (var root in GetNormalizedRoots())
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                var name = HumanizeDriveLabel(root);
                entries.Add(new PhoneStorageEntryPayload(
                    name,
                    root,
                    true,
                    LastModified: ToUnixMilliseconds(Directory.GetLastWriteTimeUtc(root))));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
            {
                _log?.Invoke($"[PcStorage] Skipped unavailable drive root '{root}': {ex.Message}");
            }
        }
        return entries.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IReadOnlyList<PhoneStorageEntryPayload>? BuildDirectoryEntries(DirectoryInfo directory)
    {
        var entries = new List<PhoneStorageEntryPayload>();
        foreach (var path in Directory.EnumerateFileSystemEntries(directory.FullName))
        {
            if (entries.Count >= PhoneStorageProtocolBounds.MaxEntriesPerChunk * PhoneStorageProtocolBounds.MaxDirectoryChunks)
                return null;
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
                Path.GetFullPath(path),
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

    private bool TryResolvePath(
        string rawPath,
        bool? requireDirectory,
        out string fullPath,
        out string root,
        out string error)
    {
        fullPath = string.Empty;
        root = string.Empty;
        error = "The requested PC path is invalid or unavailable.";
        if (string.IsNullOrWhiteSpace(rawPath) ||
            rawPath.Length > PhoneStorageProtocolBounds.MaxPathLength ||
            rawPath.Any(char.IsControl) ||
            rawPath.Skip(2).Any(character => character == ':') ||
            rawPath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]).Any(segment => segment == "..") ||
            !Path.IsPathFullyQualified(rawPath))
            return false;

        try
        {
            var resolvedPath = Path.GetFullPath(rawPath);
            fullPath = resolvedPath;
            root = GetNormalizedRoots().FirstOrDefault(candidate => IsWithinRoot(candidate, resolvedPath)) ?? string.Empty;
            if (string.IsNullOrEmpty(root) || !Directory.Exists(fullPath) && !File.Exists(fullPath))
                return false;
            if (requireDirectory == true && !Directory.Exists(fullPath))
            {
                error = "The requested path is not a folder.";
                return false;
            }
            if (requireDirectory == false && !File.Exists(fullPath))
            {
                error = "The requested path is not a file.";
                return false;
            }
            if (ContainsReparsePoint(root, fullPath))
            {
                error = "Windows link and junction paths are not available in the PC browser.";
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            error = "Windows could not access this path.";
            return false;
        }
    }

    private IReadOnlyList<string> GetNormalizedRoots() =>
        _getRoots()
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static bool ContainsReparsePoint(string root, string fullPath)
    {
        var relative = Path.GetRelativePath(root, fullPath);
        if (relative == ".") return false;
        var current = root;
        foreach (var part in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
        }
        return false;
    }

    private static bool IsWithinRoot(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) &&
            relative != ".." &&
            !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
            !relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private static bool IsSamePath(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<string> GetAccessibleDriveRoots()
    {
        var roots = new List<string>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.IsReady && drive.DriveType is DriveType.Fixed or DriveType.Removable)
                    roots.Add(drive.RootDirectory.FullName);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return roots;
    }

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

    private void SendListFailure(string deviceId, string sessionId, string path, string requestId, string error)
    {
        Send(deviceId, sessionId, MessageTypes.PcStorageListResponse,
            new PhoneStorageListResponsePayload(path, null, [], Success: false, Error: error, RequestId: requestId));
    }

    private void SendDownloadResponse(
        string deviceId,
        string sessionId,
        PhoneStorageDownloadRequestPayload request,
        bool accepted,
        string message,
        int queuedCount)
    {
        Send(deviceId, sessionId, MessageTypes.PcStorageDownloadResponse,
            new PhoneStorageDownloadResponsePayload(
                request.Path,
                accepted,
                message,
                request.BatchId,
                queuedCount));
    }

    private bool Send(string deviceId, string sessionId, string messageType, object payload)
    {
        if (_disposed) return false;
        return _sendControlMessage(deviceId, sessionId, messageType, payload);
    }

    private static string HumanizeDriveLabel(string root)
    {
        var driveRoot = Path.GetPathRoot(root);
        var driveName = (string.IsNullOrWhiteSpace(driveRoot) ? root : driveRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        try
        {
            var drive = new DriveInfo(root);
            if (!string.IsNullOrWhiteSpace(drive.VolumeLabel))
                return $"{drive.VolumeLabel} ({driveName})";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
        return $"Local Disk ({driveName})";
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
