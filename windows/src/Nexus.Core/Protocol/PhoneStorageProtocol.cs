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

public sealed record PhoneStorageListCancelPayload(string RequestId);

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
    int TotalChunks = 1,
    string? ErrorCode = null);

public sealed record PhoneStorageDownloadRequestPayload(
    string Path = "",
    IReadOnlyList<string>? Paths = null,
    string? BatchId = null);

public sealed record PhoneStorageDownloadResponsePayload(
    string Path = "",
    bool Accepted = true,
    string? Message = null,
    string? BatchId = null,
    int QueuedCount = 0,
    string? ErrorCode = null);

public static class PhoneGalleryProtocolBounds
{
    public const int MaxPageSize = 20;
    public const int MaxOffset = 1_000_000;
    public const int MaxSearchQueryLength = 128;
    public const int MaxAlbums = 40;
    public const int MaxListResponsePayloadBytes = 12 * 1024;
    public const int MaxThumbnailBytes = 8 * 1024;
    public const int MaxTransferItems = 20;
}

public sealed record PhoneGalleryAccessRequestPayload(string Action = "check_access");

public sealed record PhoneGalleryAccessStatusPayload(
    bool Granted,
    string Scope = "none",
    string? Message = null);

public sealed record PhoneGalleryListRequestPayload(
    string Collection,
    string? AlbumId,
    string? SearchQuery,
    string SortOrder,
    int Offset,
    int PageSize,
    string RequestId);

public sealed record PhoneGalleryMediaPayload(
    string ItemId,
    string DisplayName,
    string MediaType,
    string? MimeType,
    long SizeBytes,
    long DateTakenMs,
    long? DurationMs,
    int Width,
    int Height,
    string? AlbumId,
    string? AlbumName);

public sealed record PhoneGalleryListResponsePayload(
    string Collection,
    string? AlbumId,
    IReadOnlyList<PhoneGalleryMediaPayload> Items,
    bool Success,
    string? Error,
    string RequestId,
    int Offset,
    bool HasMore);

public sealed record PhoneGalleryAlbumsRequestPayload(string RequestId);

public sealed record PhoneGalleryAlbumPayload(
    string AlbumId,
    string Name,
    int ItemCount,
    string? CoverItemId,
    string? CoverMediaType)
{
    public override string ToString() => Name;
}

public sealed record PhoneGalleryAlbumsResponsePayload(
    IReadOnlyList<PhoneGalleryAlbumPayload> Albums,
    bool Success,
    string? Error,
    string RequestId);

public sealed record PhoneGalleryThumbnailRequestPayload(
    string ItemId,
    string MediaType,
    string RequestId,
    int PreviewSize = 0,
    bool Cancel = false,
    long? VideoOffset = null,
    int VideoCount = 0);

public sealed record PhoneGalleryThumbnailResponsePayload(
    string ItemId,
    string RequestId,
    string? MimeType,
    int Width,
    int Height,
    string? DataBase64,
    string? Error,
    int ChunkIndex = 0,
    int TotalChunks = 1);

public sealed record PhoneGalleryTransferRequestPayload(
    IReadOnlyList<string> ItemIds,
    string BatchId,
    string Purpose);

public sealed record PhoneGalleryTransferResponsePayload(
    bool Accepted,
    string? Message,
    string BatchId,
    int QueuedCount,
    string? ErrorCode = null);
