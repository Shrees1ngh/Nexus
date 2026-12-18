namespace Nexus.Core.Protocol;

public static class PhoneStorageProtocolBounds
{
    public const int MaxEnvelopeBytes = 16 * 1024;
    public const int MaxPathLength = 512;
    public const int MaxEntriesPerChunk = 30;
    public const int MaxListResponsePayloadBytes = 12 * 1024;
    public const int MaxDirectoryChunks = 1024;
    public const int MaxDownloadPathsPerRequest = 128;
    public const int MaxRecursiveItems = 256;
}

public sealed record PhoneStorageAccessRequestPayload(
    string Action = "request_access");

public sealed record PhoneStorageAccessStatusPayload(
    bool Granted,
    string? RootName = null,
    string? Message = null);

public sealed record PhoneStorageListRequestPayload(
    string Path = "",
    string? RequestId = null);

public sealed record PhoneStorageEntryPayload(
    string Name,
    string Path,
    bool IsDirectory,
    long SizeBytes = 0,
    long LastModified = 0,
    string? MimeType = null,
    bool CanRead = true,
    bool CanWrite = false);

public sealed record PhoneStorageListResponsePayload(
    string Path,
    string? ParentPath,
    IReadOnlyList<PhoneStorageEntryPayload> Entries,
    bool Success = true,
    string? Error = null,
    string? RequestId = null,
    int ChunkIndex = 0,
    int TotalChunks = 1);

public sealed record PhoneStorageDownloadRequestPayload(
    string Path = "",
    IReadOnlyList<string>? Paths = null,
    string? BatchId = null);

public sealed record PhoneStorageDownloadResponsePayload(
    string Path = "",
    bool Accepted = true,
    string? Message = null,
    string? BatchId = null,
    int QueuedCount = 0);
